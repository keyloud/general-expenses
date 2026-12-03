using GeneralExpenses.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace GeneralExpenses.Api.Auth;

internal static class TelegramUsers
{
    internal static async Task SaveAsync(ExpensesDbContext db, VerifiedTelegramUser user, CancellationToken ct)
    {
        // UPSERT делает два одновременных входа одного пользователя безопасными.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO users ("Id", "Name", "Username") VALUES ({user.Id}, {user.Name}, {user.Username})
            ON CONFLICT ("Id") DO UPDATE SET "Name" = EXCLUDED."Name", "Username" = EXCLUDED."Username"
            """, ct);
    }

    internal static Task ObserveWriteAccessAsync(ExpensesDbContext db, long id, TelegramWriteAccess access,
        DateTimeOffset observedAt, CancellationToken ct, string? name = null)
    {
        // Запоздалый InitData или повтор старого события не отменяет более свежую блокировку.
        var fallbackName = string.IsNullOrWhiteSpace(name) ? "Пользователь Telegram" : name;
        if (fallbackName.Length > 256) fallbackName = fallbackName[..256];
        return db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO users ("Id", "Name", "WriteAccess", "WriteAccessObservedAt", "WriteAccessChangedAt")
            VALUES ({id}, {fallbackName}, {(int)access}, {observedAt}, {observedAt})
            ON CONFLICT ("Id") DO UPDATE SET "WriteAccess" = EXCLUDED."WriteAccess",
              "WriteAccessObservedAt" = EXCLUDED."WriteAccessObservedAt",
              "WriteAccessChangedAt" = CASE WHEN users."WriteAccess" <> EXCLUDED."WriteAccess"
                THEN EXCLUDED."WriteAccessChangedAt" ELSE users."WriteAccessChangedAt" END
            WHERE users."WriteAccessObservedAt" IS NULL OR users."WriteAccessObservedAt" < EXCLUDED."WriteAccessObservedAt"
            """, ct);
    }
}
