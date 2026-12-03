using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using GeneralExpenses.Api.Auth;
using GeneralExpenses.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace GeneralExpenses.Api;

public sealed class SettlementSender(IServiceScopeFactory scopes, IHttpClientFactory clients,
    IConfiguration configuration, ILogger<SettlementSender> log) : BackgroundService
{
    private static readonly JsonSerializerOptions TelegramJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var client = clients.CreateClient("TelegramBot");
        client.BaseAddress = new Uri($"https://api.telegram.org/bot{configuration["Telegram:BotToken"]}/");
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ExpensesDbContext>();
                if (await DeliverNext(db, client, ct)) continue;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e) { log.LogWarning("Повтор доставки итога после ошибки {Type}.", e.GetType().Name); }
            await Task.Delay(TimeSpan.FromSeconds(8), ct);
        }
    }

    public async Task<bool> DeliverNext(ExpensesDbContext db, HttpClient client, CancellationToken ct)
    {
        // Отправляем зафиксированный снимок. При перезапуске задания остаются в БД,
        // а SKIP LOCKED не даёт двум экземплярам одновременно взять одно сообщение.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var rows = await db.Messages.FromSqlInterpolated($"""
            SELECT m.* FROM receipt_messages m WHERE m."NextAttempt" <= CURRENT_TIMESTAMP
            AND NOT EXISTS (SELECT 1 FROM users u WHERE u."Id" = m."ChatId" AND u."WriteAccess" = {(int)TelegramWriteAccess.Unavailable})
            AND NOT EXISTS (SELECT 1 FROM receipt_messages p WHERE p."ChatId" = m."ChatId" AND p."Id" < m."Id")
            ORDER BY m."Id" LIMIT 1 FOR UPDATE OF m SKIP LOCKED
            """).ToListAsync(ct);
        var msg = rows.SingleOrDefault();
        if (msg is null) return false;
        var buttons = new List<object[]>();
        if (msg.PaymentUrl != null) buttons.Add([new { text = "Перевести", url = msg.PaymentUrl }]);
        if (msg.OwnerLink != null) buttons.Add([new { text = "Написать создателю счёта", url = msg.OwnerLink }]);
        var keyboard = buttons.Count == 0 ? null : new { inline_keyboard = buttons };
        var attemptedAt = DateTimeOffset.UtcNow;
        bool? sent = null;
        try
        {
            using var response = await client.PostAsJsonAsync("sendMessage", new {
                chat_id = msg.ChatId, text = msg.Text, parse_mode = msg.ParseMode, reply_markup = keyboard }, TelegramJson, ct);
            if (response.IsSuccessStatusCode)
            {
                await TelegramUsers.ObserveWriteAccessAsync(db, msg.ChatId, TelegramWriteAccess.Allowed, attemptedAt, ct);
                sent = true;
            }
            else
            {
                var (description, retryAfter) = await ReadError(response, ct);
                if (IsChatUnavailable(response.StatusCode, description))
                {
                    // Сохраняем снимок. Подтверждённое разрешение разблокирует очередь этого чата.
                    await TelegramUsers.ObserveWriteAccessAsync(db, msg.ChatId, TelegramWriteAccess.Unavailable, attemptedAt, ct);
                }
                else if (response.StatusCode == HttpStatusCode.BadRequest && msg.PaymentUrl != null)
                    msg.PaymentUrl = null;
                else if (response.StatusCode == HttpStatusCode.BadRequest && msg.OwnerLink != null)
                {
                    msg.Text += "\nСоздатель счёта: " + (msg.ParseMode == "HTML" ? WebUtility.HtmlEncode(msg.OwnerLink) : msg.OwnerLink);
                    msg.OwnerLink = null;
                }
                else if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden)
                {
                    log.LogWarning("Telegram отклонил сообщение {MessageId} (HTTP {Status}).", msg.Id, (int)response.StatusCode);
                    sent = false;
                }
                else msg.NextAttempt = DateTimeOffset.UtcNow.AddSeconds(retryAfter);
            }
        }
        catch (Exception error) when (error is HttpRequestException ||
            (error is OperationCanceledException && !ct.IsCancellationRequested))
        {
            msg.NextAttempt = DateTimeOffset.UtcNow.AddSeconds(60);
        }
        if (sent is bool delivered)
        {
            // Счётчик и удаление задания фиксируются одной транзакцией. Для старых заданий строки учёта могло не быть.
            await db.Deliveries.Where(d => d.ReceiptId == msg.ReceiptId && d.ChatId == msg.ChatId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(d => d.Pending, d => d.Pending - 1)
                    .SetProperty(d => d.Failed, d => d.Failed + (delivered ? 0 : 1)), ct);
            db.Messages.Remove(msg);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private static bool IsChatUnavailable(HttpStatusCode status, string? description) =>
        status == HttpStatusCode.BadRequest && string.Equals(description, "Bad Request: chat not found", StringComparison.OrdinalIgnoreCase) ||
        status == HttpStatusCode.Forbidden && description?.ToLowerInvariant() is
            "forbidden: bot was blocked by the user" or "forbidden: bot can't initiate conversation with a user" or "forbidden: user is deactivated";

    private static async Task<(string? Description, int RetryAfter)> ReadError(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = body.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, 60);
            var description = root.TryGetProperty("description", out var text) && text.ValueKind == JsonValueKind.String
                ? text.GetString() : null;
            var retryAfter = response.StatusCode == HttpStatusCode.TooManyRequests &&
                root.TryGetProperty("parameters", out var parameters) && parameters.ValueKind == JsonValueKind.Object &&
                parameters.TryGetProperty("retry_after", out var seconds) && seconds.ValueKind == JsonValueKind.Number &&
                seconds.TryGetInt32(out var delay) ? Math.Max(1, delay) : 60;
            return (description, retryAfter);
        }
        catch (JsonException) { return (null, 60); }
    }
}
