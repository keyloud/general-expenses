using System.Net;
using System.Text.Json;
using GeneralExpenses.Api.Auth;

namespace GeneralExpenses.Api;

public record PreparedInvitation(string Id);

public sealed class TelegramInvitationShare(IHttpClientFactory clients, IConfiguration config, ICurrentUser current)
{
    private readonly string botUrl = $"https://t.me/{config["Telegram:BotUsername"]?.Trim() ?? "porovnu_expenses_bot"}";
    private sealed record TelegramResponse(bool Ok, PreparedInvitation? Result);

    public Task<PreparedInvitation> Prepare(string code, InvitationInfo invite, CancellationToken ct) =>
        PrepareMessage(Article($"{botUrl}?start=invite_{code}",
            $"Приглашение для {invite.ParticipantName} в счёт «{invite.Title}»."), ct);

    public async Task<PreparedInvitation> PrepareShared(string code, SharedInvitationMessage invite, CancellationToken ct)
    {
        var url = $"{botUrl}?startapp=join_{code}";
        var message = $"<b>{WebUtility.HtmlEncode(invite.OwnerName)} приглашает вас разделить счёт!</b>\n\n"
            + $"Счёт: «{WebUtility.HtmlEncode(invite.Title)}»\n\n"
            + "Присоединяйтесь и выберите свои позиции. Поровну посчитает, сколько нужно перевести.\n\n"
            + "────────────────\n\n<i>Вместе вкуснее. Поровну проще.</i>";
        if (Uri.TryCreate(config["Telegram:MiniAppUrl"], UriKind.Absolute, out var app) && app.Scheme == Uri.UriSchemeHttps)
        {
            url = new Uri(app, "/#/join/" + code).AbsoluteUri;
            var logo = new Uri(app, "/brand/invite.jpg").AbsoluteUri;
            var photo = new
            {
                type = "photo", id = Guid.NewGuid().ToString("N"), title = "Приглашение в Поровну",
                photo_url = logo, thumbnail_url = logo, caption = message, parse_mode = "HTML",
                reply_markup = Keyboard(url)
            };
            try { return await PrepareMessage(photo, ct); }
            catch (ReceiptException error) when (error.Status == 502 && !ct.IsCancellationRequested)
            {
                // Текстовое приглашение подходит и тогда, когда Telegram не может загрузить изображение.
            }
        }
        return await PrepareMessage(Article(url, message, "HTML"), ct);
    }

    private static object Keyboard(string url) =>
        new { inline_keyboard = new[] { new[] { new { text = "Присоединиться к счёту", url, style = "success" } } } };

    private static object Article(string url, string message, string? format = null) => new
    {
        type = "article", id = Guid.NewGuid().ToString("N"), title = "Приглашение в Поровну",
        input_message_content = new { message_text = message, parse_mode = format },
        reply_markup = Keyboard(url)
    };

    private async Task<PreparedInvitation> PrepareMessage(object result, CancellationToken ct)
    {
        var ownerId = current.Id;
        if (ownerId <= 0) throw new ReceiptException(400, "Откройте чек в Telegram для выбора получателя.");
        var token = config["Telegram:BotToken"];
        if (string.IsNullOrWhiteSpace(token)) throw new ReceiptException(503, "Отправка через Telegram недоступна.");

        var payload = new
        {
            // Это ID отправителя из сессии. Получателя он выберет в самом Telegram.
            user_id = ownerId,
            allow_user_chats = true, allow_group_chats = false, allow_channel_chats = false, allow_bot_chats = false,
            result
        };
        using var client = clients.CreateClient("TelegramBot");
        try
        {
            using var response = await client.PostAsJsonAsync($"https://api.telegram.org/bot{token}/savePreparedInlineMessage", payload, ct);
            if (response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadFromJsonAsync<TelegramResponse>(ct);
                if (body is { Ok: true, Result.Id.Length: > 0 }) return body.Result;
            }
        }
        // Ошибки сети могут содержать URL с токеном. Возвращаем безопасный текст.
        catch (HttpRequestException) { }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (JsonException) { }
        throw new ReceiptException(502, "Telegram не подготовил приглашение. Попробуйте ещё раз.");
    }
}
