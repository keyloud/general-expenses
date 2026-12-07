using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using GeneralExpenses.Api.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GeneralExpenses.Api.Auth;

[ApiController, Route("api/auth")]
public sealed class AuthController(ExpensesDbContext db, IConfiguration configuration, ICurrentUser current,
    IWebHostEnvironment environment) : ControllerBase
{
    [HttpGet("me")]
    public async Task<IActionResult> Me(CancellationToken ct)
    {
        return await Account(current.Id, null, ct);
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

    private async Task<IActionResult> Account(long userId, string? startParam, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == userId, ct);
        return user is null ? Unauthorized() : Ok(new
        {
            id = user.Id.ToString(), user.Name, user.Username, isLocal = user.Id == -1,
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

    private Task SignIn(long id) => HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
        new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id.ToString())],
            CookieAuthenticationDefaults.AuthenticationScheme)),
        new AuthenticationProperties { IsPersistent = false });
}

public sealed class TelegramLogin { [Required, StringLength(16384)] public string? InitData { get; init; } }
public sealed class LocalLogin { [Required, StringLength(256)] public string? Key { get; init; } }
