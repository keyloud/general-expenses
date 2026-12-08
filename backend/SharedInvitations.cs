using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using GeneralExpenses.Api.Data;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace GeneralExpenses.Api;

public record SharedInvitationInfo(string Title, string OwnerName, string SuggestedName, string? JoinedReceiptId,
    SharedLocalParticipant[] LocalParticipants);
public record SharedLocalParticipant(string Id, string Name);
public record SharedInvitationMessage(string Title, string OwnerName);
public record SharedInvitationName(string Token, string? Name);
public record SharedInvitationJoin(string Token, string? Name, string? LocalParticipantId = null, string? NotificationChannel = null);
public record SharedNameAvailability(bool Available);

public sealed partial class InvitationStore
{
    internal static string NewSharedToken() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(24));

    public Task<InvitationCode> IssueShared(string receiptId, CancellationToken ct) =>
        IssueShared(receiptId, null, ct);

    public Task<InvitationCode> RotateShared(string receiptId, string token, CancellationToken ct)
    {
        if (!IsSharedToken(token)) throw Unavailable();
        return IssueShared(receiptId, token, ct);
    }

    private async Task<InvitationCode> IssueShared(string receiptId, string? replaceToken, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockReceipt(receiptId, ct);
        var receipt = await db.Receipts.Include(r => r.Participants)
            .SingleOrDefaultAsync(r => r.Id == receiptId && r.OwnerUserId == current.Id, ct)
            ?? throw new ReceiptException(404, "Счёт не найден.");
        EnsureOpen(receipt);

        if (receipt.SharedInviteToken is null || receipt.SharedInviteToken == replaceToken)
        {
            receipt.SharedInviteToken = NewSharedToken();
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return new(receipt.SharedInviteToken);
    }

    private static bool IsSharedToken(string? token) => token is not null &&
        (token.Length == 32 && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
         token.Length == 48 && token.All(char.IsAsciiHexDigit));

    private IQueryable<ReceiptEntity> FindShared(string? token)
    {
        if (!IsSharedToken(token)) throw Unavailable();
        return db.Receipts.Where(r => r.SharedInviteToken == token);
    }

    public async Task<string> ReadSharedTitle(string token, CancellationToken ct) =>
        await FindShared(token).Select(r => r.Title).SingleOrDefaultAsync(ct) ?? throw Unavailable();

    public async Task<SharedInvitationMessage> ReadSharedForSharing(string token, CancellationToken ct)
    {
        var receipt = await FindShared(token).AsNoTracking().Include(r => r.Participants)
            .SingleOrDefaultAsync(r => r.OwnerUserId == current.Id, ct) ?? throw Unavailable();
        EnsureOpen(receipt);
        return new(receipt.Title, await OwnerName(receipt, ct));
    }

    public async Task<SharedInvitationInfo> PreviewShared(string token, CancellationToken ct, bool anonymous = false)
    {
        var receipt = await FindShared(token).AsNoTracking().Include(r => r.Participants).SingleOrDefaultAsync(ct)
            ?? throw Unavailable();
        if (!anonymous && AlreadyHasAccess(receipt))
            return new(receipt.Title, "", "", receipt.Id, []);
        EnsureOpen(receipt);
        var local = receipt.Participants.Where(p => !anonymous && current.CanSelectForOthers && p.AddedLocally && p.UserId == null).OrderBy(p => p.Position)
            .Select(p => new SharedLocalParticipant(p.Id, p.Name)).ToArray();
        return new(receipt.Title, await OwnerName(receipt, ct), anonymous || current.IsGuest ? "" : await SuggestedName(ct), null, local);
    }

    public async Task<SharedNameAvailability> CheckSharedName(SharedInvitationName input, CancellationToken ct)
    {
        var receipt = await FindShared(input.Token).AsNoTracking().Include(r => r.Participants).SingleOrDefaultAsync(ct)
            ?? throw Unavailable();
        if (AlreadyHasAccess(receipt)) return new(true);
        EnsureOpen(receipt);
        var name = ParticipantNames.Resolve(input.Name, current.IsGuest ? null : await SuggestedName(ct));
        return new(!ParticipantNames.Exists(receipt.Participants.Select(p => p.Name), name));
    }

    public async Task<JoinedReceipt> AcceptShared(SharedInvitationJoin input, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var query = FindShared(input.Token);
        var id = await query.Select(r => r.Id).SingleOrDefaultAsync(ct) ?? throw Unavailable();
        await LockReceipt(id, ct);
        var receipt = await query.Include(r => r.Participants).SingleOrDefaultAsync(ct) ?? throw Unavailable();
        if (AlreadyHasAccess(receipt))
        {
            await tx.CommitAsync(ct);
            return new(id, receipt.Title);
        }

        EnsureOpen(receipt);
        if (input.LocalParticipantId is { } participantId)
        {
            if (current.Id <= 0 || !current.CanSelectForOthers)
                throw new ReceiptException(403, "Привязка места доступна администратору.");
            var participant = receipt.Participants.SingleOrDefault(p => p.Id == participantId && p.AddedLocally && p.UserId == null)
                ?? throw new ReceiptException(409, "Это место больше недоступно. Выберите другое место или войдите под своим именем.",
                    "LOCAL_PARTICIPANT_UNAVAILABLE");
            participant.UserId = current.Id;
            participant.JoinedBySharedLink = true;
            // Сохраняем ID и назначения. Теперь выбор подтверждает подключившийся участник.
            participant.Finished = false;
            participant.ConfirmedByAdminId = null;
        }
        else
        {
            var name = ParticipantNames.Resolve(input.Name,
                current.IsGuest || input.NotificationChannel != null ? null : await SuggestedName(ct));
            var existingNames = receipt.Participants.Select(p => p.Name).ToArray();
            if (ParticipantNames.Exists(existingNames, name))
            {
                if (!current.IsGuest)
                    throw new ReceiptException(409, ParticipantNames.Duplicate, ParticipantNames.DuplicateCode);
                var baseName = name;
                for (var copy = 2; ParticipantNames.Exists(existingNames, name); copy++)
                {
                    var suffix = $" ({copy})";
                    var length = Math.Min(baseName.Length, 100 - suffix.Length);
                    if (char.IsHighSurrogate(baseName[length - 1])) length--;
                    name = baseName[..length].TrimEnd() + suffix;
                }
            }
            if (current.IsGuest)
            {
                var guestId = current.Id;
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""INSERT INTO users ("Id", "Name") VALUES ({guestId}, {name}) ON CONFLICT ("Id") DO NOTHING""", ct);
            }
            var vkRecipient = await ResolveNotification(input.NotificationChannel, ct);
            receipt.Participants.Add(new ParticipantEntity
            {
                ReceiptId = id,
                Id = Guid.NewGuid().ToString(),
                Name = name,
                Initial = InitialForName(name),
                Position = receipt.Participants.Select(p => p.Position).DefaultIfEmpty(-1).Max() + 1,
                UserId = current.Id,
                NotificationChannel = input.NotificationChannel,
                VkRecipientId = vkRecipient,
                JoinedBySharedLink = true
            });
        }
        receipt.Revision++;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        if (updates is not null) await updates.PublishAsync(id);
        return new(id, receipt.Title);
    }

    private async Task<long?> ResolveNotification(string? channel, CancellationToken ct)
    {
        switch (channel)
        {
            case null or "none": return null;
            case "telegram" when current.Id > 0: return null;
            case "email" when !current.IsGuest &&
                await db.Users.AnyAsync(u => u.Id == current.Id && u.Email != null, ct): return null;
            case "vk":
                var recipient = await db.VkNotificationLinks.Where(x => x.UserId == current.Id)
                    .Select(x => x.RecipientId).SingleOrDefaultAsync(ct);
                if (recipient != null) return recipient;
                break;
        }
        throw new ReceiptException(400, "Подтвердите выбранный канал уведомлений или продолжите без уведомлений.");
    }

    internal static string InitialForName(string name)
    {
        var initial = StringInfo.GetNextTextElement(name);
        return initial.Length <= 10 ? initial : name.EnumerateRunes().First().ToString();
    }

    private bool AlreadyHasAccess(ReceiptEntity receipt) =>
        receipt.OwnerUserId == current.Id || receipt.Participants.Any(p => p.UserId == current.Id);

    private async Task<string> OwnerName(ReceiptEntity receipt, CancellationToken ct) =>
        receipt.Participants.FirstOrDefault(p => p.UserId == receipt.OwnerUserId)?.Name ??
        await db.Users.Where(u => u.Id == receipt.OwnerUserId).Select(u => u.Name).SingleAsync(ct);

    private async Task<string> SuggestedName(CancellationToken ct)
    {
        if (current.Id == -1)
            throw new ReceiptException(403, "Войдите, чтобы присоединиться.");
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == current.Id, ct)
            ?? throw new ReceiptException(403, "Войдите в Telegram, чтобы присоединиться.");
        return ParticipantNames.Normalize(user.Username) ?? ParticipantNames.Normalize(user.Name) ?? "";
    }

    private static void EnsureOpen(ReceiptEntity receipt)
    {
        if (receipt.Participants.Count > 0 && receipt.Participants.All(p => p.Finished))
            throw new ReceiptException(409, "Счёт уже завершён. Присоединиться к нему нельзя.");
    }
}
