using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GeneralExpenses.Api;
using GeneralExpenses.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

public sealed partial class PostgresTests
{
    [PostgresFact]
    public async Task UndeliverableMessageDoesNotPreventDeletingItsReceipt()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.Context();
        var store = new ReceiptStore(db, new TestUser(-1));
        var receipt = await store.ReadAsync();
        db.Users.Add(new UserEntity { Id = 101, Name = "Анна", WriteAccess = TelegramWriteAccess.Unavailable });
        db.Messages.Add(new ReceiptMessage { ReceiptId = receipt.Id, ChatId = 101, Text = "Итог", NextAttempt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();

        await store.DeleteReceiptAsync(receipt.Id, Version(receipt));

        Assert.False(await db.Receipts.AnyAsync(r => r.Id == receipt.Id));
        Assert.Empty(await db.Messages.ToArrayAsync());
    }

    [PostgresFact]
    public async Task PrivateWriteAccessUpdatesResumeOnlyWaitingMessages()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.Context();
        db.Users.AddRange(new UserEntity { Id = 101, Name = "Анна" }, new UserEntity { Id = 202, Name = "Борис" });
        db.Messages.AddRange(new ReceiptMessage { ReceiptId = "demo", ChatId = 101, Text = "Первый итог", NextAttempt = DateTimeOffset.UtcNow },
            new ReceiptMessage { ReceiptId = "demo", ChatId = 202, Text = "Второй итог", NextAttempt = DateTimeOffset.UtcNow });
        db.Deliveries.AddRange(new ReceiptDelivery { ReceiptId = "demo", ChatId = 101, Pending = 1 },
            new ReceiptDelivery { ReceiptId = "demo", ChatId = 202, Pending = 1 });
        await db.SaveChangesAsync();

        var telegram = new PermissionTransport();
        var services = new ServiceCollection();
        services.AddScoped(_ => database.Context());
        services.AddHttpClient("TelegramBot").ConfigurePrimaryHttpMessageHandler(() => telegram);
        await using var provider = services.BuildServiceProvider();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Telegram:BotToken"] = "test-only", ["Telegram:MiniAppUrl"] = "https://app.example/"
        }).Build();
        using var worker = new SettlementSender(provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IHttpClientFactory>(), config, NullLogger<SettlementSender>.Instance);
        using var client = new HttpClient(telegram, disposeHandler: false) { BaseAddress = new Uri("https://test.invalid/") };

        Assert.True(await worker.DeliverNext(db, client, default));
        Assert.Equal(TelegramWriteAccess.Unavailable, await db.Users.AsNoTracking().Where(u => u.Id == 101)
            .Select(u => u.WriteAccess).SingleAsync());
        Assert.True(await worker.DeliverNext(db, client, default));
        Assert.False(await worker.DeliverNext(db, client, default));
        Assert.Equal(101, (await db.Messages.AsNoTracking().SingleAsync()).ChatId);
        Assert.Equal(0, await db.Deliveries.Where(d => d.ChatId == 202).Select(d => d.Pending).SingleAsync());

        using var bot = new TelegramChatBot(provider.GetRequiredService<IHttpClientFactory>(),
            provider.GetRequiredService<IServiceScopeFactory>(), config, NullLogger<TelegramChatBot>.Instance);
        await bot.StartAsync(default);
        try { await telegram.Acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { await bot.StopAsync(default); }
        Assert.Equal(TelegramWriteAccess.Allowed, await db.Users.AsNoTracking().Where(u => u.Id == 101)
            .Select(u => u.WriteAccess).SingleAsync());
        Assert.Equal(TelegramWriteAccess.Unavailable, await db.Users.AsNoTracking().Where(u => u.Id == 303)
            .Select(u => u.WriteAccess).SingleAsync());
        Assert.True(await worker.DeliverNext(db, client, default));
        Assert.False(await worker.DeliverNext(db, client, default));
        Assert.Equal(new long[] { 101, 202, 101 }, telegram.Sends);
        Assert.Empty(await db.Messages.ToArrayAsync());
        Assert.All(await db.Deliveries.AsNoTracking().ToArrayAsync(), d => Assert.True(d.Pending == 0 && d.Failed == 0));
    }

    [PostgresFact]
    public async Task RateLimitRetainsTheMessageAndHonoursRetryAfter()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.Context();
        var snapshot = new SettlementMessages.Personal("Ужин", "Аня", 0, false, 0, [], null);
        db.Messages.Add(new ReceiptMessage { ReceiptId = "demo", ChatId = 101, Text = SettlementMessages.Save(snapshot),
            ParseMode = SettlementMessages.PersonalFormat, NextAttempt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        var network = new LimitedTelegram();
        using var client = new HttpClient(network) { BaseAddress = new Uri("https://test.invalid/") };
        using var services = new ServiceCollection().AddHttpClient().BuildServiceProvider();
        using var worker = new SettlementSender(services.GetRequiredService<IServiceScopeFactory>(),
            services.GetRequiredService<IHttpClientFactory>(), new ConfigurationBuilder().Build(), NullLogger<SettlementSender>.Instance);
        var start = DateTimeOffset.UtcNow;
        Assert.True(await worker.DeliverNext(db, client, default));
        Assert.True((await db.Messages.AsNoTracking().SingleAsync()).NextAttempt >= start.AddSeconds(25));
        Assert.False(await worker.DeliverNext(db, client, default));
        Assert.Equal(new[] { "/sendRichMessage" }, network.Methods);
    }

    private sealed class LimitedTelegram : HttpMessageHandler
    {
        public List<string> Methods { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Methods.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                { Content = JsonContent.Create(new { ok = false, parameters = new { retry_after = 25 } }) });
        }
    }

    private sealed class PermissionTransport : HttpMessageHandler
    {
        public List<long> Sends { get; } = [];
        public TaskCompletionSource Acknowledged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            if (request.RequestUri!.AbsolutePath.EndsWith("/sendMessage", StringComparison.Ordinal))
            {
                var chatId = body.GetProperty("chat_id").GetInt64();
                Sends.Add(chatId);
                if (Sends.Count == 1) return new(HttpStatusCode.Forbidden)
                {
                    Content = JsonContent.Create(new { ok = false, description = "Forbidden: bot can't initiate conversation with a user" })
                };
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { ok = true }) };
            }
            if (body.GetProperty("offset").GetInt64() != 0)
            {
                Acknowledged.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            Assert.Contains("my_chat_member", body.GetProperty("allowed_updates").EnumerateArray().Select(x => x.GetString()));
            var time = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeSeconds();
            object membership(long update, long id, long date, string before, string after) => new
            {
                update_id = update, my_chat_member = new
                {
                    date, chat = new { id, type = "private" }, old_chat_member = new { status = before }, new_chat_member = new { status = after }
                }
            };
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { ok = true, result = new object[]
                {
                    membership(1, 101, time, "member", "kicked"),
                    membership(2, 101, time + 1, "kicked", "member"),
                    new { update_id = 3, message = new { date = time + 2, chat = new { id = 101, type = "private" },
                        write_access_allowed = new { from_request = true } } },
                    membership(4, 101, time, "member", "kicked"), // Старое событие после разрешения.
                    membership(5, 303, time, "member", "kicked")
                } })
            };
        }
    }
}
