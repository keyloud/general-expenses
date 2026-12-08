using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GeneralExpenses.Api;
using GeneralExpenses.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

public sealed partial class PostgresTests
{
    [PostgresFact]
    public async Task AdminFinishingForAllSendsTheFullSettlementOnlyToTheAdmin()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.Context();
        db.Users.AddRange(new UserEntity { Id = 101, Name = "Автор" }, new UserEntity { Id = 202, Name = "Борис" },
            new UserEntity { Id = 303, Name = "Ира" });
        await db.SaveChangesAsync();
        async Task<ReceiptDto> AsAdmin(Func<ReceiptStore, Task<ReceiptDto>> action)
        {
            await using var context = database.Context();
            return await action(new ReceiptStore(context, new TestUser(101, true)));
        }

        var receipt = await AsAdmin(s => s.CreateAsync(new() { RequestId = Guid.NewGuid(), Title = "Бар",
            Participants = ["Автор", "Борис", "Вика", "Ира"] }));
        var id = receipt.Id;
        var people = receipt.Participants;
        receipt = await AsAdmin(s => s.IdentifyOwnerAsync(id, people[0].Id));
        var invite = await new InvitationStore(db, new TestUser(101)).Issue(id, people[1].Id, default);
        await new InvitationStore(db, new TestUser(202)).Accept(invite.Token, default);
        var secondInvite = await new InvitationStore(db, new TestUser(101)).Issue(id, people[3].Id, default);
        await new InvitationStore(db, new TestUser(303)).Accept(secondInvite.Token, default);
        receipt = await AsAdmin(s => s.ReadAsync(receiptId: id));
        receipt = await AsAdmin(s => s.AddAsync(Item(receipt, "Пиво", 50000), receiptId: id));
        var beer = receipt.Items.Single().Id;
        receipt = await AsAdmin(s => s.AddAsync(Item(receipt, "Чай", 15000), receiptId: id));
        var tea = receipt.Items.Last().Id;
        receipt = await database.Run(s => s.SelectAsync(tea, people[3].Id, Select(receipt), receiptId: id), 303);
        receipt = await database.Run(s => s.FinishAsync(id, Version(receipt)), 303);
        receipt = await AsAdmin(s => s.FinishAsync(id, Version(receipt)));
        Assert.Equal(409, (await Assert.ThrowsAsync<ReceiptException>(() => AsAdmin(s =>
            s.AdminConfirmAsync(id, null, Version(receipt), true)))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<ReceiptException>(() => database.Run(s =>
            s.AdminConfirmAsync(id, null, Version(receipt), true), 202))).Status);
        receipt = await AsAdmin(s => s.SelectAsync(beer, people[1].Id, Select(receipt), receiptId: id));
        receipt = await AsAdmin(s => s.AdminConfirmAsync(id, people[1].Id, Version(receipt), true));
        Assert.True(receipt.Participants[1].Finished);
        receipt = await AsAdmin(s => s.AdminConfirmAsync(id, people[1].Id, Version(receipt), false));
        Assert.False(receipt.Participants[1].Finished);
        Assert.True(receipt.Participants[0].Finished);
        var before = receipt;
        Assert.False(before.IsPaid);
        receipt = await AsAdmin(s => s.AdminConfirmAsync(id, null, Version(before), true));
        Assert.True(receipt.IsCompleted);
        Assert.True(receipt.IsPaid);
        var store = new ReceiptStore(db, new TestUser(101, true));
        Assert.True(Assert.Single(await store.ListAsync()).IsPaid);
        await AsAdmin(s => s.AdminConfirmAsync(id, null, Version(before), true));
        Assert.Equal(409, (await Assert.ThrowsAsync<ReceiptException>(() => AsAdmin(s =>
            s.AdminConfirmAsync(id, people[1].Id, Version(receipt), false)))).Status);
        var message = await db.Messages.AsNoTracking().SingleAsync();
        Assert.Equal(101, message.ChatId);
        Assert.Equal(SettlementMessages.SummaryFormat, message.ParseMode);
        var storedSummary = SettlementMessages.ReadSummary(message.Text);
        Assert.Equal(new[] { "Автор", "Борис", "Вика", "Ира" }, storedSummary.Sections.Select(section => section.Participant));
        Assert.Equal(new long[] { 0, 50000, 0, 15000 }, storedSummary.Sections.Select(section => section.Amount));
        Assert.Equal("Пиво", Assert.Single(storedSummary.Sections[1].Positions).Name);
        Assert.Equal(65000, storedSummary.Amount);

        var network = new FakeSettlementTelegram(supportsRich: true);
        await DeliverSettlements(db, network);
        Assert.True((await store.ReadAsync(receiptId: id)).IsPaid);
        var summary = Assert.Single(network.Messages);
        Assert.Equal(101, summary.Key);
        Assert.Equal(1, network.RichAttempts);
        var html = summary.Value.GetProperty("rich_message").GetProperty("html").GetString();
        Assert.Contains("Итого по участникам", html);
        Assert.Contains("<h1>650,00 ₽</h1>", html);
        Assert.Contains("<table bordered striped compact>", html);
        Assert.Contains("Ира — 150,00 ₽", html);
        Assert.False(summary.Value.TryGetProperty("reply_markup", out _));
        Assert.Equal(101, (await db.Deliveries.AsNoTracking().SingleAsync()).ChatId);
        var delivery = await new ReceiptStore(db, new TestUser(101, true)).ReadAdminDeliveryAsync(id, default);
        Assert.Equal(new ReceiptDeliveryStatus("sent", IsSummary: true), delivery.Participants[people[0].Id]);
        Assert.Equal(new ReceiptDeliveryStatus("unknown"), delivery.Participants[people[1].Id]);
        Assert.Equal(new ReceiptDeliveryStatus("unknown"), delivery.Participants[people[3].Id]);
        Assert.Equal("unlinked", delivery.Participants[people[2].Id].Status);
    }

    [PostgresFact]
    public async Task SelfConfirmedParticipantGetsOwnMessageWhenAdminConfirmsOtherSeats()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.Context();
        db.Users.AddRange(new UserEntity { Id = 101, Name = "Админ" }, new UserEntity { Id = 202, Name = "Аня" });
        await db.SaveChangesAsync();
        var admin = new ReceiptStore(db, new TestUser(101, true));
        var receipt = await admin.CreateAsync(new() { RequestId = Guid.NewGuid(), Title = "Обед", Participants = ["Аня", "Ира"] });
        var id = receipt.Id;
        var a = receipt.Participants[0].Id;
        var b = receipt.Participants[1].Id;
        var code = await new InvitationStore(db, new TestUser(101)).Issue(id, a, default);
        await new InvitationStore(db, new TestUser(202)).Accept(code.Token, default);
        receipt = await admin.ReadAsync(receiptId: id);
        receipt = await admin.AddAsync(Item(receipt, "Суп", 40000), receiptId: id);
        receipt = await admin.SelectAsync(receipt.Items.Single().Id, b, Select(receipt), receiptId: id);
        receipt = await admin.AdminConfirmAsync(id, b, Version(receipt), true);
        receipt = await database.Run(s => s.FinishAsync(id, Version(receipt)), 202);
        Assert.True(receipt.IsCompleted);
        var messages = await db.Messages.AsNoTracking().ToDictionaryAsync(m => m.ChatId);
        var summary = SettlementMessages.ReadSummary(messages[101].Text);
        Assert.Equal(40000, summary.Amount);
        Assert.Equal(new[] { "Аня", "Ира" }, summary.Sections.Select(section => section.Participant));
        var personal = SettlementMessages.Read(messages[202].Text);
        Assert.Equal(0, personal.Amount);
        Assert.Equal(0, personal.PositionCount);
        Assert.Null(personal.Payment);
    }

    [PostgresFact]
    public async Task OwnerConfirmingTheirOwnSeatReceivesASummary()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.Context();
        db.Users.Add(new UserEntity { Id = 101, Name = "Админ" });
        await db.SaveChangesAsync();
        var admin = new ReceiptStore(db, new TestUser(101, true));
        var receipt = await admin.CreateOwnedAsync(new() { RequestId = Guid.NewGuid(), Title = "Свой счёт" });
        var person = Assert.Single(receipt.Participants);
        receipt = await admin.AddAsync(Item(receipt, "Чай", 15000), receiptId: receipt.Id);
        receipt = await admin.SelectAsync(receipt.Items[0].Id, person.Id, Select(receipt), receiptId: receipt.Id);
        receipt = await admin.AdminConfirmAsync(receipt.Id, person.Id, Version(receipt), true);

        Assert.True(receipt.IsCompleted);
        Assert.False(receipt.CanRequestAdminSettlement);
        var message = await db.Messages.AsNoTracking().SingleAsync();
        Assert.Equal(SettlementMessages.SummaryFormat, message.ParseMode);
        var summary = SettlementMessages.ReadSummary(message.Text);
        Assert.Equal(15000, Assert.Single(summary.Sections).Amount);
        Assert.Null(message.PaymentUrl);
    }

    [PostgresFact]
    public async Task BrowserSettlementQueuesOnlyTheSelectedChannels()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.Context();
        db.Users.AddRange(new UserEntity { Id = -10, Name = "Создатель", Email = "owner@example.com" },
            new UserEntity { Id = -11, Name = "Участник", Email = "guest@example.com" },
            new UserEntity { Id = 202, Name = "Telegram" });
        db.VkNotificationLinks.Add(new() { UserId = -12, RecipientId = 303, TokenHash = "connected", ExpiresAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        var owner = new TestUser(-10);
        var store = new ReceiptStore(db, owner);
        var receipt = await store.CreateOwnedAsync(new()
            { RequestId = Guid.NewGuid(), Title = "Встреча", PaymentPhone = "+79991234567" });
        var id = receipt.Id;
        var token = (await new InvitationStore(db, owner).IssueShared(id, default)).Token;
        await new InvitationStore(db, new TestUser(-11)).AcceptShared(new(token, "Почта", NotificationChannel: "email"), default);
        await new InvitationStore(db, new TestUser(202)).AcceptShared(new(token, "Телеграм", NotificationChannel: "telegram"), default);
        await new InvitationStore(db, new TestUser(-12, IsGuest: true)).AcceptShared(new(token, "ВКонтакте", NotificationChannel: "vk"), default);
        await new InvitationStore(db, new TestUser(-13, IsGuest: true)).AcceptShared(new(token, "Гость", NotificationChannel: "none"), default);
        receipt = await store.ReadAsync(receiptId: id);
        receipt = await store.AddAsync(Item(receipt, "Ужин", 50000), receiptId: id);
        foreach (var userId in new long[] { -10, -11, 202, -12, -13 })
        {
            var actor = new ReceiptStore(db, new TestUser(userId));
            var own = await actor.ReadAsync(receiptId: id);
            await actor.SelectAsync(own.Items[0].Id, own.MyParticipantId!, Select(own), receiptId: id);
        }
        foreach (var userId in new long[] { -10, -11, 202, -12, -13 })
        {
            var actor = new ReceiptStore(db, new TestUser(userId));
            var own = await actor.ReadAsync(receiptId: id);
            receipt = await actor.FinishAsync(id, Version(own));
        }
        Assert.True(receipt.IsCompleted);
        Assert.Equal("+79991234567", receipt.Payment?.Phone);
        var queued = await db.Messages.AsNoTracking().ToDictionaryAsync(message => message.ChatId);
        Assert.Equal(4, queued.Count);
        Assert.Equal("owner@example.com", queued[-10].EmailAddress);
        Assert.Equal(5, SettlementMessages.ReadSummary(queued[-10].Text).Sections.Length);
        Assert.Equal("guest@example.com", queued[-11].EmailAddress);
        Assert.Equal("Почта", SettlementMessages.Read(queued[-11].Text).Participant);
        Assert.Null(queued[202].EmailAddress);
        Assert.Equal(303L, queued[-12].VkRecipientId);
        Assert.False(queued.ContainsKey(-13));
    }

    [PostgresFact]
    public async Task WholePortionsConfirmationsAndPrivateNotifications()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.Context();
        db.Users.AddRange(new UserEntity { Id = 101, Name = "Аня", Username = "owner" },
            new UserEntity { Id = 202, Name = "Борис" });
        await db.SaveChangesAsync();
        var owner = new ReceiptStore(db, new TestUser(101));
        var requestId = Guid.NewGuid();
        Task<ReceiptDto> Create(string phone) => owner.CreateAsync(new() { RequestId = requestId, Title = "Бар <&>",
            PaymentPhone = phone, PaymentBank = "А & Б", PaymentUrl = "https://pay.example/receipt", Participants = ["Аня", "Борис"] });
        Assert.Equal(400, (await Assert.ThrowsAsync<ReceiptException>(() => Create("+7 777 123-45-67"))).Status);
        var receipt = await Create("8 (999) 123-45-67");
        Assert.Equal(receipt.Id, (await Create("9991234567")).Id);
        Assert.False(Assert.Single(await owner.ListAsync()).IsCompleted);
        var id = receipt.Id;
        var a = receipt.Participants[0].Id;
        var b = receipt.Participants[1].Id;
        await owner.IdentifyOwnerAsync(id, a);
        var invite = await new InvitationStore(db, new TestUser(101)).Issue(id, b, default);
        await new InvitationStore(db, new TestUser(202)).Accept(invite.Token, default);
        receipt = await database.Run(s => s.ReadAsync(receiptId: id), 101);
        receipt = await database.Run(s => s.AddAsync(new ItemRequest { Name = "Пиво", Amount = 90000, Quantity = 3,
            ByPortion = true, InstanceId = receipt.InstanceId, Revision = receipt.Revision }, receiptId: id), 101);
        var beer = receipt.Items.Single().Id;
        receipt = await database.Run(s => s.AddAsync(Item(receipt, "Пицца", 60001), receiptId: id), 101);
        var pizza = receipt.Items.Last().Id;
        SelectionRequest Count(int n) => new() { Selected = n > 0, Count = n, Revision = receipt.Revision, InstanceId = receipt.InstanceId };
        receipt = await database.Run(s => s.SelectAsync(beer, a, Count(2), receiptId: id), 101);
        Assert.Equal(60000, receipt.Result.Totals[a]);
        Assert.Equal(90001, receipt.Result.Unassigned);
        receipt = await database.Run(s => s.FinishAsync(id, Version(receipt)), 101);
        Assert.True(receipt.Participants.Single(p => p.Id == a).Finished);
        Assert.Empty(await db.Messages.ToArrayAsync());
        Assert.Equal(409, (await Assert.ThrowsAsync<ReceiptException>(() =>
            database.Run(s => s.FinishAsync(id, Version(receipt)), 202))).Status);
        Assert.Equal(409, (await Assert.ThrowsAsync<ReceiptException>(() =>
            database.Run(s => s.AddAsync(Item(receipt, "Суп", 15000), receiptId: id), 101))).Status);
        Assert.Equal(409, (await Assert.ThrowsAsync<ReceiptException>(() =>
            database.Run(s => s.SelectAsync(beer, b, Count(2), receiptId: id), 202))).Status);
        receipt = await database.Run(s => s.SelectAsync(beer, b, Count(1), receiptId: id), 202);
        receipt = await database.Run(s => s.SelectAsync(pizza, b, Select(receipt), receiptId: id), 202);
        Assert.Equal(0, receipt.Result.Unassigned);
        Assert.True(receipt.Participants.Single(p => p.Id == a).Finished);
        Assert.Empty(await db.Messages.ToArrayAsync());
        Assert.Equal(409, (await Assert.ThrowsAsync<ReceiptException>(() =>
            database.Run(s => s.SelectAsync(pizza, a, Select(receipt), receiptId: id), 101))).Status);
        receipt = await database.Run(s => s.ReopenAsync(id, Version(receipt)), 101);
        Assert.False(receipt.Participants.Single(p => p.Id == a).Finished);
        Assert.Equal(60000, receipt.Result.Totals[a]);
        receipt = await database.Run(s => s.SelectAsync(pizza, a, Select(receipt), receiptId: id), 101);
        Assert.False(receipt.Participants.Single(p => p.Id == a).Finished);
        receipt = await database.Run(s => s.FinishAsync(id, Version(receipt)), 202);
        Assert.Empty(await db.Messages.ToArrayAsync());
        var final = await database.Run(s => s.FinishAsync(id, Version(receipt)), 101);
        Assert.True(final.IsCompleted);
        Assert.True(Assert.Single(await owner.ListAsync()).IsCompleted);
        Assert.True((await database.Run(s => s.ReadAsync(receiptId: id), 202)).IsCompleted);
        Assert.Equal(409, (await Assert.ThrowsAsync<ReceiptException>(() =>
            database.Run(s => s.ReopenAsync(id, Version(final)), 101))).Status);
        Assert.Equal(409, (await Assert.ThrowsAsync<ReceiptException>(() =>
            database.Run(s => s.ReopenAsync(id, Version(final)), 202))).Status);
        Assert.Equal(409, (await Assert.ThrowsAsync<ReceiptException>(() =>
            database.Run(s => s.DeleteAsync(beer, Version(final), receiptId: id), 101))).Status);
        Assert.Equal(409, (await Assert.ThrowsAsync<ReceiptException>(() => owner.DeleteReceiptAsync(id, Version(final)))).Status);
        await database.Run(s => s.FinishAsync(id, Version(receipt)), 101); // Повтор после потери ответа.
        Assert.Equal(90001, final.Result.Totals[a]);
        Assert.Equal(60000, final.Result.Totals[b]);
        var messages = await db.Messages.AsNoTracking().OrderBy(m => m.ChatId).ToArrayAsync();
        Assert.Equal(2, messages.Length);
        var ownerSummary = SettlementMessages.ReadSummary(messages[0].Text);
        var ownerText = WebUtility.HtmlDecode(SettlementMessages.Render(ownerSummary, rich: false));
        Assert.Contains("Пиво · 2 порц.", ownerText);
        Assert.Contains("Пицца · ½ доли", ownerText);
        Assert.Equal(new long[] { 90001, 60000 }, ownerSummary.Sections.Select(section => section.Amount));
        Assert.Equal("https://pay.example/receipt", messages[1].PaymentUrl);
        Assert.Equal("https://t.me/owner", messages[1].OwnerLink);

        var network = new FakeSettlementTelegram(supportsRich: true);
        await DeliverSettlements(db, network);
        Assert.Equal(new long[] { 101, 202 }, network.Messages.Keys.Order());
        Assert.All(network.Messages.Values, payload => Assert.False(payload.TryGetProperty("parse_mode", out _)));
        var guestMessage = network.Messages[202];
        var guestHtml = guestMessage.GetProperty("rich_message").GetProperty("html").GetString();
        Assert.Contains("<h2>Бар &lt;&amp;&gt;</h2>", guestHtml);
        Assert.Contains("<h1>600,00 ₽</h1>", guestHtml);
        Assert.Contains("<code>+79991234567</code>", guestHtml);
        Assert.Contains("А &amp; Б", guestHtml);
        var guestButtons = guestMessage.GetProperty("reply_markup").GetProperty("inline_keyboard");
        Assert.Equal("https://pay.example/receipt", guestButtons[0][0].GetProperty("url").GetString());
        Assert.Equal("success", guestButtons[0][0].GetProperty("style").GetString());
        Assert.Equal("+79991234567", guestButtons[1][0].GetProperty("copy_text").GetProperty("text").GetString());
        Assert.Equal("600,00", guestButtons[2][0].GetProperty("copy_text").GetProperty("text").GetString());
        Assert.Equal("https://t.me/owner", guestButtons[3][0].GetProperty("url").GetString());
        Assert.False(network.Messages[101].TryGetProperty("reply_markup", out _));
        Assert.Empty(await db.Messages.ToArrayAsync());
        var admin = new ReceiptStore(db, new TestUser(101, true));
        var delivery = await admin.ReadAdminDeliveryAsync(id, default);
        Assert.All(delivery.Participants.Values, person => Assert.Equal("sent", person.Status));
        await db.Deliveries.Where(d => d.ReceiptId == id).ExecuteDeleteAsync();
        var legacy = await admin.ReadAdminDeliveryAsync(id, default);
        Assert.All(legacy.Participants.Values, person => Assert.Equal("unknown", person.Status));
        Assert.True((await admin.ReadAsync(receiptId: id)).IsPaid);
        Assert.True(Assert.Single(await admin.ListAsync()).IsPaid);
    }

    private static async Task DeliverSettlements(ExpensesDbContext db, HttpMessageHandler network)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider();
        using var worker = ActivatorUtilities.CreateInstance<SettlementSender>(provider);
        using var client = new HttpClient(network) { BaseAddress = new Uri("https://test.invalid/") };
        while (await worker.DeliverNext(db, client, default)) { }
    }

    private sealed class FakeSettlementTelegram(bool supportsRich = false) : HttpMessageHandler
    {
        public Dictionary<long, JsonElement> Messages { get; } = [];
        public int RichAttempts { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var method = request.RequestUri!.AbsolutePath;
            if (method == "/sendRichMessage")
            {
                RichAttempts++;
                if (!supportsRich) return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            else Assert.Equal("/sendMessage", method);
            var payload = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Messages.Add(payload.GetProperty("chat_id").GetInt64(), payload);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
