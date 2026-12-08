using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using GeneralExpenses.Api.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace GeneralExpenses.Api.Auth;

public sealed class EmailLogin(ExpensesDbContext db, PostboxMail mail, IDataProtectionProvider protection)
{
    private readonly IDataProtector codes = protection.CreateProtector("Porovnu.EmailLogin.v1");

    public async Task Send(string? input, CancellationToken ct)
    {
        var email = Normalize(input);
        if (!mail.Configured) throw new ReceiptException(503, "Вход по почте пока недоступен.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await Lock(email, ct);
        var challenge = await db.EmailChallenges.FindAsync([email], ct);
        var now = DateTimeOffset.UtcNow;
        if (challenge is not null && challenge.SentAt > now.AddMinutes(-1))
            throw new ReceiptException(429, "Запросите новый код через минуту.");
        if (challenge is null)
        {
            challenge = new EmailChallenge { Email = email };
            db.EmailChallenges.Add(challenge);
        }
        var code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6");
        challenge.ProtectedCode = codes.Protect(code);
        challenge.SentAt = now;
        challenge.Attempts = 0;
        try { await mail.Send(email, "Код входа в «Поровну»", $"Ваш код: {code}. Он действует 10 минут.", ct); }
        catch (SmtpException) { throw new ReceiptException(503, "Не удалось отправить письмо. Повторите попытку."); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new ReceiptException(503, "Почтовый сервис не ответил. Повторите попытку."); }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<long> Verify(string? input, string? code, CancellationToken ct)
    {
        var email = Normalize(input);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await Lock(email, ct);
        var challenge = await db.EmailChallenges.FindAsync([email], ct);
        if (challenge is null || challenge.SentAt <= DateTimeOffset.UtcNow.AddMinutes(-10) ||
            challenge.Attempts >= 5 || challenge.ProtectedCode.Length == 0)
            throw new ReceiptException(400, "Код недействителен. Запросите новый.");

        if (!Matches(challenge.ProtectedCode, code))
        {
            challenge.Attempts++;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            throw new ReceiptException(400, "Неверный код.");
        }

        challenge.ProtectedCode = "";
        var user = await db.Users.SingleOrDefaultAsync(u => u.Email == email, ct);
        if (user is null)
        {
            user = new UserEntity { Id = AuthController.NewBrowserId(), Name = email.Split('@')[0], Email = email };
            db.Users.Add(user);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return user.Id;
    }

    private bool Matches(string protectedCode, string? input)
    {
        if (input is null || input.Length != 6 || !input.All(char.IsAsciiDigit)) return false;
        try
        {
            return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(codes.Unprotect(protectedCode)),
                Encoding.ASCII.GetBytes(input));
        }
        catch (CryptographicException) { return false; }
    }

    private Task Lock(string email, CancellationToken ct) => db.Database.ExecuteSqlInterpolatedAsync(
        $"SELECT pg_advisory_xact_lock(hashtextextended({email}, 0))", ct);

    private static string Normalize(string? input)
    {
        var value = input?.Trim() ?? "";
        if (value.Length > 254 || !MailAddress.TryCreate(value, out var address) || address.Address != value)
            throw new ReceiptException(400, "Укажите адрес электронной почты.");
        return value.ToLowerInvariant();
    }
}
