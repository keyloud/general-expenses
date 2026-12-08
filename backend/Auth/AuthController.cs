using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using GeneralExpenses.Api.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace GeneralExpenses.Api.Auth;

[ApiController, Route("api/auth")]
public sealed class AuthController(ExpensesDbContext db, IConfiguration configuration, ICurrentUser current,
    IWebHostEnvironment environment) : ControllerBase
{
    internal static long NewBrowserId()
    {
        long id;
        do { id = BitConverter.ToInt64(RandomNumberGenerator.GetBytes(sizeof(long))) | long.MinValue; }
        while (id == -1);
        return id;
    }

    [HttpGet("me")]
    public async Task<IActionResult> Me(CancellationToken ct)
    {
        return await Account(current.Id, null, ct);
    }

    [AllowAnonymous, HttpPost("guest")]
    [EnableRateLimiting("receipt-invitations")]
    public async Task<IActionResult> Guest()
    {
        // Establish the cookie before joining so a lost join response can safely be retried.
        if (User.Identity?.IsAuthenticated != true)
        {
            await SignIn(NewBrowserId(), guest: true);
        }
        return Ok(new { ready = true });
    }

    [AllowAnonymous, HttpGet("telegram-web")]
    public IActionResult TelegramWeb(bool invited = false)
    {
        if (!TelegramWebLogin.Enabled(configuration))
            return Redirect(invited ? "/?notify=telegram&login=telegram-unavailable" : "/?login=telegram-unavailable");
        return Challenge(new AuthenticationProperties { RedirectUri = invited ? "/?notify=telegram" : "/" },
            TelegramWebLogin.SchemeName);
    }

    [AllowAnonymous, HttpPost("email/send"), EnableRateLimiting("email-sign-in")]
    public async Task<IActionResult> SendEmail(EmailLoginRequest input, [FromServices] EmailLogin login, CancellationToken ct)
    {
        try { await login.Send(input.Email, ct); return Ok(new { sent = true }); }
        catch (ReceiptException error) { return Problem(statusCode: error.Status, title: error.Message); }
    }

    [AllowAnonymous, HttpPost("email/verify"), EnableRateLimiting("email-sign-in")]
    public async Task<IActionResult> VerifyEmail(EmailLoginRequest input, [FromServices] EmailLogin login, CancellationToken ct)
    {
        try
        {
            var id = await login.Verify(input.Email, input.Code, ct);
            await SignIn(id);
            return await Account(id, null, ct, guest: false);
        }
        catch (ReceiptException error) { return Problem(statusCode: error.Status, title: error.Message); }
    }

    [AllowAnonymous, HttpPost("telegram")]
    public async Task<IActionResult> Telegram(TelegramLogin request, CancellationToken ct)
    {
        var launch = ValidateLaunch(request);
        if (launch is null) return Problem(statusCode: 401, title: "Не удалось подтвердить вход. Закройте приложение и откройте его заново в Telegram.");
        await TelegramUsers.SaveAsync(db, launch.User, ct);
        await ObserveLaunch(launch, ct);
        await SignIn(launch.User.Id);
        return await Account(launch.User.Id, launch.StartParam, ct);
    }

    [HttpPost("telegram-context")]
    public async Task<IActionResult> TelegramContext(TelegramLogin request, CancellationToken ct)
    {
        var launch = ValidateLaunch(request);
        if (launch is null || launch.User.Id != current.Id) return Unauthorized();
        await ObserveLaunch(launch, ct);
        return await Account(launch.User.Id, launch.StartParam, ct);
    }

    private TelegramLaunch? ValidateLaunch(TelegramLogin request) =>
        TelegramInitData.ValidateLaunch(request.InitData!, configuration["Telegram:BotToken"] ?? "", DateTimeOffset.UtcNow);

    private Task ObserveLaunch(TelegramLaunch launch, CancellationToken ct) => launch.AllowsWrite
        ? TelegramUsers.ObserveWriteAccessAsync(db, launch.User.Id, TelegramWriteAccess.Allowed, launch.IssuedAt, ct)
        : Task.CompletedTask;

    [AllowAnonymous, HttpPost("local")]
    public async Task<IActionResult> Local(LocalLogin request, CancellationToken ct)
    {
        if (!environment.IsDevelopment()) return NotFound();
        var expected = configuration["Auth:LocalKey"];
        // Нет ключа на сервере — локальный вход выключен. localhost сам по себе не даёт прав.
        if (string.IsNullOrEmpty(expected) || expected.Length < 32 ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(expected)),
                SHA256.HashData(Encoding.UTF8.GetBytes(request.Key!))))
            return Problem(statusCode: 401, title: "Неверный ключ локального входа.");
        await SignIn(-1);
        return await Account(-1, null, ct);
    }

    private async Task<IActionResult> Account(long userId, string? startParam, CancellationToken ct, bool? guest = null)
    {
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == userId, ct);
        return user is null ? Unauthorized() : Ok(new
        {
            id = user.Id.ToString(), user.Name, user.Username, isLocal = user.Id == -1, isGuest = guest ?? current.IsGuest,
            telegramNotifications = user.Id > 0,
            canSelectForOthers = CurrentUser.HasAdminAccess(configuration, user.Id),
            writeAccess = user.WriteAccess.ToString().ToLowerInvariant(), startParam
        });
    }

    [HttpPost("logout")]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Ok(new { signedOut = true });
    }

    private Task SignIn(long id, bool guest = false) => HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
        new ClaimsPrincipal(new ClaimsIdentity(AuthClaims(id, guest),
            CookieAuthenticationDefaults.AuthenticationScheme)),
        new AuthenticationProperties { IsPersistent = guest, ExpiresUtc = guest ? DateTimeOffset.UtcNow.AddDays(90) : null });

    private static List<Claim> AuthClaims(long id, bool guest)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, id.ToString()) };
        if (guest) claims.Add(new("porovnu:guest", "true"));
        return claims;
    }
}

public sealed class TelegramLogin { [Required, StringLength(16384)] public string? InitData { get; init; } }
public sealed class LocalLogin { [Required, StringLength(256)] public string? Key { get; init; } }
public sealed record EmailLoginRequest([property: StringLength(254)] string? Email, [property: StringLength(6)] string? Code = null);
