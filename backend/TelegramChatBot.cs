using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GeneralExpenses.Api.Auth;
using GeneralExpenses.Api.Data;

namespace GeneralExpenses.Api;

// Telegram отдаёт команды исходящему HTTPS-запросу. Публичный webhook для этого не нужен.
public sealed class TelegramChatBot(
    IHttpClientFactory clients, IServiceScopeFactory scopes, IConfiguration config, ILogger<TelegramChatBot> log)
    : BackgroundService
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private sealed record Account(long Id, bool IsBot, string FirstName, string? LastName, string? Username);
    private sealed record Chat(long Id, string Type, string? FirstName);
    private sealed record Message(Chat Chat, Account? From, string? Text, long? Date, JsonElement? WriteAccessAllowed);
    private sealed record Member(string Status);
    private sealed record Membership(Chat Chat, long Date, Member OldChatMember, Member NewChatMember);
    private sealed record Update(long UpdateId, Message? Message, Membership? MyChatMember);
    private sealed record Batch(bool Ok, Update[] Result);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var client = clients.CreateClient("TelegramBot");
        var token = config["Telegram:BotToken"];
        if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("Заполните Telegram:BotToken.");
        var app = new Uri(config["Telegram:MiniAppUrl"]!, UriKind.Absolute);
        if (app.Scheme != Uri.UriSchemeHttps) throw new InvalidOperationException("Для кнопки чека нужен HTTPS-адрес.");
        client.BaseAddress = new Uri($"https://api.telegram.org/bot{token}/");
        long offset = 0;
        var connected = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var response = await client.PostAsJsonAsync("getUpdates",
                    new { offset, timeout = 25, allowed_updates = new[] { "message", "my_chat_member" } }, ct);
                response.EnsureSuccessStatusCode();
                var updates = await response.Content.ReadFromJsonAsync<Batch>(Json, ct);
                if (updates?.Ok != true) throw new HttpRequestException("Telegram не вернул обновления.");
                if (!connected)
                {
                    log.LogInformation("Связь с Telegram установлена, бот принимает команды.");
                    connected = true;
                }
                foreach (var update in updates.Result)
                {
                    if (update.Message is { } msg) await Reply(client, app, msg, ct);
                    if (update.MyChatMember is { Chat.Type: "private", Chat.Id: > 0 } change)
                    {
                        if (change.NewChatMember.Status == "kicked")
                            await ObserveAccess(change.Chat, TelegramWriteAccess.Unavailable, change.Date, ct);
                        else if (change.OldChatMember.Status == "kicked" && change.NewChatMember.Status == "member")
                            await ObserveAccess(change.Chat, TelegramWriteAccess.Allowed, change.Date, ct);
                    }
                    // Подтверждаем сообщение только после обработки. При временном сбое
                    // повторное принятие тем же аккаунтом сохраняет одну запись в чеке.
                    offset = update.UpdateId + 1;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                // URL Bot API содержит секрет. Не пишем URL, содержимое команды или тело ответа.
                log.LogWarning("Не удалось обработать Telegram update ({Type}, HTTP {Status}). Повтор через 5 секунд.",
                    error.GetType().Name, (error as HttpRequestException)?.StatusCode);
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
    }

    private async Task Reply(HttpClient client, Uri app, Message message, CancellationToken ct)
    {
        if (message.Chat.Type != "private" || message.Chat.Id <= 0) return;
        if (message.WriteAccessAllowed is { ValueKind: JsonValueKind.Object })
        {
            await ObserveAccess(message.Chat, TelegramWriteAccess.Allowed, message.Date, ct, message.From?.FirstName);
            return;
        }
        var sender = message.From;
        if (sender is null || sender.IsBot || sender.Id != message.Chat.Id || message.Text is null) return;
        var command = message.Text.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (command.Length == 0 || command[0] != "/start") return;
        await ObserveAccess(message.Chat, TelegramWriteAccess.Allowed, message.Date, ct,
            (sender.FirstName + " " + sender.LastName).Trim());

        var url = app.AbsoluteUri;
        var label = "Мои счета";
        var text = "Откройте свои счета или перейдите по ссылке-приглашению от друга.";
        if (command.Length == 2)
        {
            const string prefix = "invite_";
            const string sharedPrefix = "join_";
            const string settlementPrefix = "settlement_";
            if (command[1].StartsWith(settlementPrefix, StringComparison.Ordinal))
            {
                var receiptId = command[1][settlementPrefix.Length..];
                if (receiptId == "demo" || Guid.TryParseExact(receiptId, "D", out _))
                {
                    try
                    {
                        await using var scope = scopes.CreateAsyncScope();
                        var store = scope.ServiceProvider.GetRequiredService<ReceiptStore>();
                        var summaries = await store.ReadAdminSettlementFromChat(receiptId, sender.Id, ct);
                        foreach (var summary in summaries)
                        {
                            using var reply = await SettlementSender.SendSummary(client, sender.Id, summary, null, ct);
                            await CheckReply(reply, ct);
                        }
                        return;
                    }
                    catch (ReceiptException e) { text = e.Message; }
                }
                else text = "Сводка по этому счёту недоступна.";
            }
            else if (command[1].StartsWith(sharedPrefix, StringComparison.Ordinal))
            {
                var code = command[1][sharedPrefix.Length..];
                await using var scope = scopes.CreateAsyncScope();
                var invitations = scope.ServiceProvider.GetRequiredService<InvitationStore>();
                try
                {
                    var title = await invitations.ReadSharedTitle(code, ct);
                    text = $"Вас пригласили в счёт «{title}».";
                    label = "Присоединиться к счёту";
                    url = Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(app.AbsoluteUri, "join", code);
                }
                catch (ReceiptException e) { text = e.Message; }
            }
            else if (!command[1].StartsWith(prefix, StringComparison.Ordinal))
                text = "Неизвестное приглашение. Попросите владельца прислать новую ссылку.";
            else
            {
                await using var scope = scopes.CreateAsyncScope();
                var invitations = scope.ServiceProvider.GetRequiredService<InvitationStore>();
                try
                {
                    var user = new VerifiedTelegramUser(sender.Id, (sender.FirstName + " " + sender.LastName).Trim(), sender.Username);
                    var joined = await invitations.AcceptFromChat(command[1][prefix.Length..], user, ct);
                    text = $"Чек «{joined.Title}» добавлен в ваши счета.";
                    label = "Открыть чек";
                    url = Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(app.AbsoluteUri, "receipt", joined.ReceiptId);
                }
                catch (ReceiptException e) { text = e.Message; }
            }
        }

        await SendReply(client, sender.Id, text, ct,
            new { inline_keyboard = new[] { new[] { new { text = label, web_app = new { url } } } } });
    }

    private async Task ObserveAccess(Chat chat, TelegramWriteAccess access, long? date, CancellationToken ct, string? name = null)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ExpensesDbContext>();
        await TelegramUsers.ObserveWriteAccessAsync(db, chat.Id, access,
            date is > 0 ? DateTimeOffset.FromUnixTimeSeconds(date.Value) : DateTimeOffset.UtcNow, ct, name ?? chat.FirstName);
    }

    private static async Task SendReply(HttpClient client, long chatId, string text, CancellationToken ct, object? keyboard = null)
    {
        object payload = keyboard is null ? new { chat_id = chatId, text } : new { chat_id = chatId, text, reply_markup = keyboard };
        using var sent = await client.PostAsJsonAsync("sendMessage", payload, ct);
        await CheckReply(sent, ct);
    }

    private static async Task CheckReply(HttpResponseMessage sent, CancellationToken ct)
    {
        // Пользователь мог заблокировать бота, пока тот работал с БД.
        if (sent.StatusCode == HttpStatusCode.Forbidden) return;
        if ((int)sent.StatusCode == 429)
        {
            using var body = JsonDocument.Parse(await sent.Content.ReadAsStringAsync(ct));
            if (body.RootElement.TryGetProperty("parameters", out var p) && p.TryGetProperty("retry_after", out var delay))
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(delay.GetInt32(), 1)), ct);
        }
        sent.EnsureSuccessStatusCode();
    }
}
