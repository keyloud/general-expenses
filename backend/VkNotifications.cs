using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GeneralExpenses.Api.Auth;
using GeneralExpenses.Api.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace GeneralExpenses.Api;

public sealed class VkNotifications(IConfiguration configuration, IHttpClientFactory clients)
{
    internal bool Enabled => configuration.GetValue<long?>("Vk:CommunityId") > 0 &&
        !string.IsNullOrWhiteSpace(configuration["Vk:SendToken"]) &&
        !string.IsNullOrWhiteSpace(configuration["Vk:CallbackSecret"]) &&
        !string.IsNullOrWhiteSpace(configuration["Vk:Confirmation"]);

    internal static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    internal async Task<bool?> Send(long recipient, long jobId, string text, CancellationToken ct)
    {
        using var client = clients.CreateClient("VkNotifications");
        using var values = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["user_id"] = recipient.ToString(), ["random_id"] = (jobId % int.MaxValue + 1).ToString(),
            ["message"] = text, ["access_token"] = configuration["Vk:SendToken"]!, ["v"] = "5.199"
        });
        using var response = await client.PostAsync("https://api.vk.com/method/messages.send", values, ct);
        if (!response.IsSuccessStatusCode) return null;
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (json.RootElement.TryGetProperty("response", out _)) return true;
        if (json.RootElement.TryGetProperty("error", out var error) && error.TryGetProperty("error_code", out var code)
            && code.TryGetInt32(out var number) && number is 5 or 7 or 15 or 100 or 901 or 902) return false;
        return null;
    }

    internal bool MatchesCallback(JsonElement data)
    {
        if (!Enabled || data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("group_id", out var group) || group.ValueKind != JsonValueKind.Number ||
            !group.TryGetInt64(out var groupId) || groupId != configuration.GetValue<long>("Vk:CommunityId") ||
            !data.TryGetProperty("secret", out var secret) || secret.ValueKind != JsonValueKind.String) return false;
        return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(Hash(secret.GetString()!)),
            Convert.FromHexString(Hash(configuration["Vk:CallbackSecret"]!)));
    }
}

[ApiController, Route("api/notifications/vk")]
public sealed class VkNotificationsController(ExpensesDbContext db, ICurrentUser current, IConfiguration configuration,
    VkNotifications vk) : ControllerBase
{
    [HttpPost("link"), EnableRateLimiting("receipt-invitations")]
    public async Task<IActionResult> Link(CancellationToken ct)
    {
        if (!vk.Enabled) return Problem(statusCode: 503, title: "Уведомления ВКонтакте пока недоступны.");
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO vk_notification_links ("UserId", "TokenHash", "ExpiresAt")
            VALUES ({current.Id}, {VkNotifications.Hash(token)}, {DateTimeOffset.UtcNow.AddMinutes(10)})
            ON CONFLICT ("UserId") DO UPDATE SET "TokenHash" = EXCLUDED."TokenHash",
                "ExpiresAt" = EXCLUDED."ExpiresAt", "RecipientId" = NULL
            """, ct);
        return Ok(new { code = "Поровну " + token, url = "https://vk.me/club" + configuration["Vk:CommunityId"] });
    }

    [HttpGet("link"), EnableRateLimiting("receipt-invitations")]
    public async Task<IActionResult> Status(CancellationToken ct) => Ok(new
    {
        connected = await db.VkNotificationLinks.AnyAsync(x => x.UserId == current.Id && x.RecipientId != null, ct)
    });

    [AllowAnonymous, HttpPost("callback")]
    [RequestSizeLimit(32768)]
    public async Task<IActionResult> Callback(JsonElement data, CancellationToken ct)
    {
        if (!vk.MatchesCallback(data)) return NotFound();
        if (data.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String)
        {
            if (type.GetString() == "confirmation") return Content(configuration["Vk:Confirmation"]!);
            if (type.GetString() == "message_new" && data.TryGetProperty("object", out var obj) &&
                obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty("message", out var message) &&
                message.ValueKind == JsonValueKind.Object && message.TryGetProperty("text", out var text) &&
                text.ValueKind == JsonValueKind.String && message.TryGetProperty("from_id", out var from) &&
                from.ValueKind == JsonValueKind.Number && from.TryGetInt64(out var id) && id > 0 &&
                message.TryGetProperty("peer_id", out var peer) && peer.ValueKind == JsonValueKind.Number &&
                peer.TryGetInt64(out var peerId) && peerId == id)
            {
                var command = text.GetString()!.Trim();
                if (command.StartsWith("Поровну ", StringComparison.OrdinalIgnoreCase) && command.Length == 40)
                {
                    var hash = VkNotifications.Hash(command[8..].ToLowerInvariant());
                    await db.VkNotificationLinks.Where(x => x.TokenHash == hash && x.RecipientId == null &&
                        x.ExpiresAt > DateTimeOffset.UtcNow).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.RecipientId, id), ct);
                }
            }
        }
        return Content("ok");
    }
}
