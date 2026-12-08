using GeneralExpenses.Api.Auth;
using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using GeneralExpenses.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace GeneralExpenses.Api;

// Scoped-сервис: один DbContext на HTTP-запрос. DbContext не потокобезопасен,
// поэтому его нельзя регистрировать Singleton, как прежнее хранилище в памяти.
public sealed class ReceiptStore(ExpensesDbContext db, ICurrentUser current, ReceiptUpdates? updates = null)
{
    private IQueryable<ReceiptEntity> Graph => db.Receipts
        .Include(x => x.Participants).Include(x => x.Items).ThenInclude(x => x.Assignments).AsSplitQuery(); // AsSplitQuery разделяет один большой SQL на несколько SELECT, чтобы не размножать строки при JOIN нескольких коллекций.

    private IQueryable<ReceiptEntity> Visible => db.Receipts.Where(r =>
        r.OwnerUserId == current.Id || r.Participants.Any(p => p.UserId == current.Id));

    private bool CanManageLocal(ReceiptEntity receipt, ParticipantEntity? participant) =>
        receipt.OwnerUserId == current.Id && participant is { AddedLocally: true, UserId: null };

    public Task<bool> CanReadAsync(string receiptId, CancellationToken ct) =>
        Visible.AnyAsync(r => r.Id == receiptId, ct);

    private ReceiptDto View(ReceiptEntity entity)
    {
        var receipt = ReceiptMapping.ToDto(entity);
        var userId = current.Id;
        var participantId = entity.Participants.SingleOrDefault(p => p.UserId == userId)?.Id;
        return receipt with
        {
            MyParticipantId = participantId,
            IsOwner = entity.OwnerUserId == userId,
            CanSelectForOthers = current.CanSelectForOthers,
            Phrase = receipt.Phrase ?? ReceiptCategories.LegacyPhrase(receipt.Id),
            Payment = receipt.IsCompleted && entity.OwnerUserId != userId && participantId != null &&
                receipt.Result.Totals.GetValueOrDefault(participantId) > 0
                ? new ReceiptPayment(entity.PaymentPhone, entity.PaymentBank, entity.PaymentUrl) : null,
            CanRequestAdminSettlement = receipt.IsCompleted && userId > 0 &&
                entity.Participants.Any(p => p.ConfirmedByAdminId == userId)
        };
    }

    public async Task<ReceiptDto> ReadAsync(CancellationToken ct = default, string receiptId = "demo")
    {
        // Несколько SELECT должны видеть одну версию данных даже при параллельной записи.
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var entity = await Graph.AsNoTracking().Where(x => Visible.Any(r => r.Id == x.Id)).SingleOrDefaultAsync(x => x.Id == receiptId, ct) ?? throw new ReceiptException(404, "Счёт не найден.");
        var result = View(entity);
        await transaction.CommitAsync(ct);
        return result;
    }

    private async Task<ReceiptDto> ChangeAsync(Func<ReceiptState, ReceiptDto> change, CancellationToken ct, string receiptId,
        string? selectingFor = null, bool adminMode = false, ReceiptImportEntity? import = null,
        IReadOnlyList<ReceiptPhotoUpload>? photos = null)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // FOR UPDATE блокирует строку чека в PostgreSQL до конца транзакции.
        // Это работает и при двух процессах API, в отличие от C# lock.
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM receipts WHERE \"Id\" = {receiptId} FOR UPDATE", ct);
        var entity = await Graph.Where(x => Visible.Any(r => r.Id == x.Id)).SingleOrDefaultAsync(x => x.Id == receiptId, ct) ?? throw new ReceiptException(404, "Счёт не найден.");
        if (selectingFor is null && entity.OwnerUserId != current.Id)
            throw new ReceiptException(403, "Это действие доступно владельцу счёта.");
        var target = selectingFor is null ? null : entity.Participants.SingleOrDefault(p => p.Id == selectingFor);
        if (selectingFor is not null && target?.UserId != current.Id && !(adminMode && current.CanSelectForOthers)
            && !CanManageLocal(entity, target))
            throw new ReceiptException(403, "Можно выбирать позиции за себя и за свои локальные места.");
        if (import is not null && await db.ReceiptImports.FindAsync([receiptId, import.ImportId], ct) is { } previousImport)
        {
            if (previousImport.PayloadHash != import.PayloadHash)
                throw new ReceiptException(409, "Этот черновик уже добавлен. Обновите чек, чтобы увидеть позиции.");
            await transaction.CommitAsync(ct);
            return View(entity);
        }
        var before = ReceiptMapping.ToDto(entity);
        if (before.IsCompleted) throw new ReceiptException(409, "Счёт завершён. Итоги зафиксированы.");
        var selectionConfirmed = selectingFor is null
            ? entity.Participants.Any(p => p.Finished && p.UserId == current.Id) : target?.Finished == true;
        if (selectionConfirmed)
            throw new ReceiptException(409, "Выбор уже подтверждён. Участнику нужно нажать «Изменить чек».");
        if (entity.Participants.Count > 0 && entity.Participants.All(p => p.Finished))
            throw new ReceiptException(409, "Чтобы продолжить распределение, снимите подтверждение кнопкой «Изменить чек».");
        var state = new ReceiptState(before);
        var result = change(state); // Здесь проверяются revision и бизнес-правила.
        ReceiptMapping.Apply(entity, result);
        if (import is not null) db.ReceiptImports.Add(import);
        if (photos is not null) await StagePhotosAsync(receiptId, photos, ct);
        // Переподтверждают только те, у кого поменялись позиции, доли или суммы.
        foreach (var person in entity.Participants.Where(p => p.Finished))
            if (!ReceiptCalculator.Lines(before, person.Id).SequenceEqual(ReceiptCalculator.Lines(result, person.Id)))
            {
                person.Finished = false;
                person.ConfirmedByAdminId = null;
            }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        if (updates is not null) await updates.PublishAsync(receiptId);
        // После изменения сохраняем в ответе и права текущего пользователя.
        return View(entity);
    }

    public Task<ReceiptDto> AddAsync(ItemRequest request, CancellationToken ct = default, string receiptId = "demo") => ChangeAsync(s => s.Add(request), ct, receiptId);
    public Task<ReceiptDto> ChangeCategoryAsync(string receiptId, ReceiptCategoryRequest request, CancellationToken ct)
    {
        ValidateCategory(request.Category);
        return ChangeAsync(state => state.ChangeCategory(request), ct, receiptId);
    }

    public Task<ReceiptDto> ImportAsync(string receiptId, ImportItemsRequest request, CancellationToken ct,
        IReadOnlyList<ReceiptPhotoUpload>? photos = null)
    {
        if (request.ImportId is not Guid id || id == Guid.Empty)
            throw new ReceiptException(400, "Передайте идентификатор импорта.");
        ValidateCategory(request.RecognizedCategory);
        ValidateCategory(request.CategorySelection?.Category);
        // Для старых запросов оставляем прежнее представление. Уже сохранённый
        // идентификатор импорта должен пройти идемпотентную проверку после обновления.
        var payload = request.Items?.All(item => item is null or
            { PurchaseQuantity: null, PurchaseUnit: null, PurchaseUnitAmount: null }) == true
            ? JsonSerializer.SerializeToUtf8Bytes(request.Items.Select(item => item is null ? null : new
                { item.Name, item.Amount, item.Quantity, item.ByPortion }))
            : JsonSerializer.SerializeToUtf8Bytes(request.Items);
        var hash = Convert.ToHexString(SHA256.HashData(payload));
        if (photos is { Count: > 0 })
            hash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                hash + ":" + string.Join(":", photos.Select(p => p.Id)))));
        if (request.RecognizedCategory.HasValue || request.CategorySelection is not null)
            hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
                { hash, request.RecognizedCategory, request.CategorySelection })));
        return ChangeAsync(state => state.Import(request), ct, receiptId,
            import: new ReceiptImportEntity { ReceiptId = receiptId, ImportId = id, PayloadHash = hash }, photos: photos);
    }

    public async Task EnsureCanImportAsync(string receiptId, CancellationToken ct)
    {
        var receipt = await Visible.Where(r => r.Id == receiptId).Select(r => new
        {
            r.OwnerUserId,
            Locked = r.Participants.Any(p => p.UserId == current.Id && p.Finished) ||
                (r.Participants.Any() && r.Participants.All(p => p.Finished))
        }).SingleOrDefaultAsync(ct) ?? throw new ReceiptException(404, "Счёт не найден.");
        if (receipt.OwnerUserId != current.Id)
            throw new ReceiptException(403, "Это действие доступно владельцу счёта.");
        if (receipt.Locked)
            throw new ReceiptException(409, "Счёт закрыт для редактирования.");
    }

    public async Task EnsureCanAttachPhotosAsync(string receiptId, CancellationToken ct)
    {
        var owner = await Visible.Where(r => r.Id == receiptId).Select(r => (long?)r.OwnerUserId)
            .SingleOrDefaultAsync(ct) ?? throw new ReceiptException(404, "Счёт не найден.");
        if (owner != current.Id) throw new ReceiptException(403, "Прикрепить фото может только владелец счёта.");
    }

    public async Task AttachPhotosAsync(string receiptId, IReadOnlyList<ReceiptPhotoUpload> photos, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Загрузка и импорт используют одну блокировку и один порядок снимков.
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM receipts WHERE \"Id\" = {receiptId} FOR UPDATE", ct);
        await EnsureCanAttachPhotosAsync(receiptId, ct);
        var changed = await StagePhotosAsync(receiptId, photos, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        if (changed && updates is not null) await updates.PublishAsync(receiptId);
    }

    private async Task<bool> StagePhotosAsync(string receiptId, IReadOnlyList<ReceiptPhotoUpload> photos, CancellationToken ct)
    {
        var currentPhotos = db.Photos.Where(p => p.ReceiptId == receiptId);
        var ids = photos.Select(p => p.Id).ToArray();
        var existing = (await currentPhotos.Where(p => ids.Contains(p.Id)).Select(p => p.Id).ToArrayAsync(ct)).ToHashSet();
        var added = photos.Where(photo => existing.Add(photo.Id)).ToArray();
        if (added.Length == 0) return false;
        var position = await currentPhotos.MaxAsync(p => (long?)p.Position, ct) ?? -1;
        foreach (var photo in added)
            db.Photos.Add(new ReceiptPhotoEntity
            {
                ReceiptId = receiptId, Id = photo.Id, Name = photo.Name, ContentType = photo.ContentType,
                Data = photo.Data, Position = ++position
            });
        return true;
    }

    public async Task<ReceiptPhotoDto[]> ListPhotosAsync(string receiptId, CancellationToken ct)
    {
        if (!await CanReadAsync(receiptId, ct)) throw new ReceiptException(404, "Счёт не найден.");
        return await db.Photos.Where(photo => photo.ReceiptId == receiptId)
            .OrderBy(photo => photo.Position).Select(photo => new ReceiptPhotoDto(photo.Id, photo.Name)).ToArrayAsync(ct);
    }

    public async Task<ReceiptPhotoEntity> ReadPhotoAsync(string receiptId, string photoId, CancellationToken ct) =>
        await db.Photos.AsNoTracking().SingleOrDefaultAsync(photo => photo.ReceiptId == receiptId && photo.Id == photoId &&
            Visible.Any(r => r.Id == receiptId), ct) ?? throw new ReceiptException(404, "Фото не найдено.");

    public Task<ReceiptDto> EditAsync(string id, ItemRequest request, CancellationToken ct = default, string receiptId = "demo") => ChangeAsync(s => s.Edit(id, request), ct, receiptId);
    public Task<ReceiptDto> DeleteAsync(string id, ChangeRequest request, CancellationToken ct = default, string receiptId = "demo") => ChangeAsync(s => s.Delete(id, request), ct, receiptId);
    public Task<ReceiptDto> SelectAsync(string id, string personId, SelectionRequest request, CancellationToken ct = default, string receiptId = "demo") =>
        ChangeAsync(s => s.Select(id, personId, request), ct, receiptId, personId, request.AdminMode);
    public Task<ReceiptDto> ResetAsync(ChangeRequest request, CancellationToken ct = default, string receiptId = "demo") =>
        ChangeAsync(s => current.CanSelectForOthers ? s.Reset(request) : throw new ReceiptException(403, "Сброс общего выбора доступен администратору."), ct, receiptId);

    public Task<ReceiptDto> FinishAsync(string receiptId, ChangeRequest version, CancellationToken ct = default) =>
        SetFinishedAsync(receiptId, version, true, ct);

    public Task<ReceiptDto> ReopenAsync(string receiptId, ChangeRequest version, CancellationToken ct = default) =>
        SetFinishedAsync(receiptId, version, false, ct);

    public async Task<ReceiptDto> AddLocalParticipantAsync(string receiptId, LocalParticipantRequest request, CancellationToken ct)
    {
        if (!current.CanSelectForOthers) throw new ReceiptException(403, "Добавление локальных участников доступно только администратору.");
        var name = ParticipantNames.Resolve(request.Name, null);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM receipts WHERE \"Id\" = {receiptId} FOR UPDATE", ct);
        var entity = await Graph.Where(r => Visible.Any(v => v.Id == r.Id)).SingleOrDefaultAsync(r => r.Id == receiptId, ct)
            ?? throw new ReceiptException(404, "Счёт не найден.");
        if (entity.InstanceId != request.InstanceId || entity.Revision != request.Revision)
            throw new ReceiptException(409, "Чек изменился. Обновите его и повторите действие.");
        if (entity.Participants.Count > 0 && entity.Participants.All(p => p.Finished))
            throw new ReceiptException(409, "Счёт закрыт для добавления участников.");
        if (ParticipantNames.Exists(entity.Participants.Select(p => p.Name), name))
            throw new ReceiptException(409, ParticipantNames.Duplicate, ParticipantNames.DuplicateCode);

        entity.Participants.Add(new ParticipantEntity
        {
            ReceiptId = receiptId, Id = Guid.NewGuid().ToString(), Name = name, Initial = InvitationStore.InitialForName(name),
            Position = entity.Participants.Select(p => p.Position).DefaultIfEmpty(-1).Max() + 1, AddedLocally = true
        });
        entity.Revision++;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        if (updates is not null) await updates.PublishAsync(receiptId);
        return View(entity);
    }

    public Task<ReceiptDto> ConfirmLocalParticipantAsync(string receiptId, string participantId, ChangeRequest version,
        bool finished, CancellationToken ct) => SetFinishedAsync(receiptId, version, finished, ct, participantId: participantId);

    public async Task<ReceiptDto> RemoveParticipantAsync(string receiptId, string participantId, ChangeRequest version, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM receipts WHERE \"Id\" = {receiptId} FOR UPDATE", ct);
        var entity = await Graph.SingleOrDefaultAsync(r => r.Id == receiptId && r.OwnerUserId == current.Id, ct)
            ?? throw new ReceiptException(404, "Счёт не найден.");
        if (View(entity).IsCompleted || entity.InstanceId != version.InstanceId || entity.Revision != version.Revision)
            throw new ReceiptException(409, "Чек уже завершён или изменился. Обновите его.");
        var person = entity.Participants.SingleOrDefault(p => p.Id == participantId && p.UserId != entity.OwnerUserId)
            ?? throw new ReceiptException(404, "Участник не найден.");
        var assignedItems = entity.Items.Where(item => item.Assignments.Any(a => a.ParticipantId == person.Id)).ToArray();
        var affected = assignedItems.SelectMany(item => item.Assignments).Select(a => a.ParticipantId).ToHashSet();
        foreach (var item in assignedItems)
            item.Assignments.RemoveAll(a => a.ParticipantId == person.Id);
        entity.Participants.Remove(person);
        foreach (var remaining in entity.Participants.Where(p => affected.Contains(p.Id)))
        {
            remaining.Finished = false;
            remaining.ConfirmedByAdminId = null;
        }
        if (View(entity).IsCompleted && entity.Participants.FirstOrDefault(p => p.UserId == entity.OwnerUserId) is { } owner)
        {
            owner.Finished = false;
            owner.ConfirmedByAdminId = null;
        }
        entity.Revision++;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        if (updates is not null) await updates.PublishAsync(receiptId);
        return View(entity);
    }

    public async Task<ReceiptDto> AttachParticipantAsync(string receiptId, string participantId,
        AttachParticipantRequest request, CancellationToken ct)
    {
        if (!current.CanSelectForOthers) throw new ReceiptException(403, "Доступно только администратору.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM receipts WHERE \"Id\" = {receiptId} FOR UPDATE", ct);
        var entity = await Graph.Where(r => Visible.Any(v => v.Id == r.Id)).SingleOrDefaultAsync(r => r.Id == receiptId, ct)
            ?? throw new ReceiptException(404, "Счёт не найден.");
        if (View(entity).IsCompleted || entity.InstanceId != request.InstanceId || entity.Revision != request.Revision)
            throw new ReceiptException(409, "Чек уже завершён или изменился. Обновите его.");
        var local = entity.Participants.SingleOrDefault(p => p.Id == participantId && p.AddedLocally && !p.UserId.HasValue)
            ?? throw new ReceiptException(404, "Свободное локальное место не найдено.");
        var guest = entity.Participants.SingleOrDefault(p => p.Id == request.JoiningParticipantId &&
            p.JoinedBySharedLink && p.UserId.HasValue && p.UserId != entity.OwnerUserId)
            ?? throw new ReceiptException(404, "Подключившийся участник не найден.");
        if (guest.Finished || entity.Items.Any(item => item.Assignments.Any(a => a.ParticipantId == guest.Id)))
            throw new ReceiptException(409, "Участник уже распределил позиции или подтвердил выбор.");

        // Release the receipt/user unique key before reusing it for the reserved seat.
        entity.Participants.Remove(guest);
        await db.SaveChangesAsync(ct);
        local.UserId = guest.UserId;
        local.NotificationChannel = guest.NotificationChannel;
        local.VkRecipientId = guest.VkRecipientId;
        local.JoinedBySharedLink = true;
        local.Finished = false;
        local.ConfirmedByAdminId = null;
        entity.Revision++;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        if (updates is not null) await updates.PublishAsync(receiptId);
        return View(entity);
    }

    public Task<ReceiptDto> AdminConfirmAsync(string receiptId, string? participantId, ChangeRequest version, bool finished, CancellationToken ct = default)
    {
        if (!current.CanSelectForOthers) throw new ReceiptException(403, "Доступно только администратору.");
        return SetFinishedAsync(receiptId, version, finished, ct, true, participantId);
    }

    private async Task<ReceiptDto> SetFinishedAsync(string receiptId, ChangeRequest version, bool finished, CancellationToken ct,
        bool asAdmin = false, string? participantId = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM receipts WHERE \"Id\" = {receiptId} FOR UPDATE", ct);
        var entity = await Graph.Where(r => Visible.Any(v => v.Id == r.Id)).SingleOrDefaultAsync(r => r.Id == receiptId, ct)
            ?? throw new ReceiptException(404, "Счёт не найден.");
        var targets = entity.Participants.Where(p => asAdmin
            ? participantId == null || p.Id == participantId
            : participantId is null ? p.UserId == current.Id : p.Id == participantId && CanManageLocal(entity, p)).ToArray();
        if (targets.Length == 0)
        {
            if (asAdmin) throw new ReceiptException(404, "Участник не найден.");
            throw new ReceiptException(403, participantId is null ? "Для подтверждения займите своё место в счёте."
                : "Владелец может подтверждать выбор только за свободное локальное место.");
        }
        var before = View(entity);
        if (!finished && before.IsCompleted) throw new ReceiptException(409, "Счёт завершён. Итоги зафиксированы.");
        var changed = targets.Any(p => p.Finished != finished);
        if (changed)
        {
            if (finished && before.Items.Length == 0) throw new ReceiptException(400, "В чеке пока нет позиций.");
            if (before.InstanceId != version.InstanceId || before.Revision != version.Revision)
                throw new ReceiptException(409, "Чек изменился. Проверьте актуальные суммы и повторите действие.");
            if (finished && before.Result.Unassigned > 0 && entity.Participants.All(p => p.Finished || targets.Contains(p)))
                throw new ReceiptException(409, "Перед последним подтверждением распределите остаток.");
            var adminAction = asAdmin && (participantId is null || targets[0].UserId != current.Id);
            foreach (var person in targets.Where(p => p.Finished != finished))
            {
                person.Finished = finished;
                person.ConfirmedByAdminId = finished && adminAction ? current.Id : null;
            }
            entity.Revision++;
            // Последнее подтверждение и очередь сообщений фиксируем под одной блокировкой.
            var after = View(entity);
            if (after.IsCompleted)
                await QueueSettlement(entity, after, adminAction ? current.Id : null, asAdmin && participantId is null, ct);
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        if (changed && updates is not null) await updates.PublishAsync(receiptId);
        return View(entity);
    }

    private async Task QueueSettlement(ReceiptEntity entity, ReceiptDto receipt, long? completedByAdmin,
        bool finishedForEveryone, CancellationToken ct)
    {
        var owner = await db.Users.AsNoTracking().SingleAsync(u => u.Id == entity.OwnerUserId, ct);
        var link = owner.Id <= 0 ? null : string.IsNullOrWhiteSpace(owner.Username)
            ? $"tg://user?id={owner.Id}" : $"https://t.me/{owner.Username}";
        var people = entity.Participants.OrderBy(p => p.Position).ToArray();
        var summaryRecipients = finishedForEveryone
            ? completedByAdmin is > 0 ? new HashSet<long> { completedByAdmin.Value } : []
            : owner.Id > 0 || owner.Email != null ? [owner.Id] : [];
        var participantAccounts = people.Where(p => p.UserId.HasValue).Select(p => p.UserId!.Value).ToArray();
        var emails = await db.Users.AsNoTracking().Where(u => participantAccounts.Contains(u.Id) && u.Email != null)
            .ToDictionaryAsync(u => u.Id, u => u.Email, ct);
        var messages = new List<ReceiptMessage>();
        foreach (var recipient in summaryRecipients)
        {
            var summary = SettlementMessages.ForAdmin(receipt, people.Select(p => p.Id).ToArray());
            foreach (var part in summary)
                messages.Add(new ReceiptMessage { ReceiptId = entity.Id, ChatId = recipient,
                    Text = SettlementMessages.Save(part), ParseMode = SettlementMessages.SummaryFormat,
                    EmailAddress = recipient == owner.Id ? owner.Email : null,
                    OwnerLink = recipient == owner.Id ? null : link, NextAttempt = DateTimeOffset.UtcNow });
        }
        foreach (var person in people.Where(p => !finishedForEveryone && p.UserId.HasValue &&
            p.NotificationChannel != "none" && (p.VkRecipientId.HasValue || p.UserId > 0 || emails.ContainsKey(p.UserId.Value)) &&
            !summaryRecipients.Contains(p.UserId.Value)))
        {
            var isOwner = person.UserId == owner.Id;
            var canPay = !isOwner && receipt.Result.Totals[person.Id] > 0;
            foreach (var message in SettlementMessages.For(receipt, person.Id, isOwner, owner.Name,
                canPay ? entity.PaymentPhone : null, canPay ? entity.PaymentBank : null, canPay && entity.PaymentUrl != null))
                messages.Add(new ReceiptMessage { ReceiptId = entity.Id, ChatId = person.UserId!.Value,
                    Text = SettlementMessages.Save(message), OwnerLink = link, ParseMode = SettlementMessages.PersonalFormat,
                    EmailAddress = person.VkRecipientId.HasValue ? null : emails.GetValueOrDefault(person.UserId.Value),
                    VkRecipientId = person.VkRecipientId,
                    PaymentUrl = canPay ? entity.PaymentUrl : null,
                    NextAttempt = DateTimeOffset.UtcNow });
        }
        db.Messages.AddRange(messages);
        db.Deliveries.AddRange(messages.GroupBy(message => message.ChatId).Select(group =>
            new ReceiptDelivery { ReceiptId = entity.Id, ChatId = group.Key, Pending = group.Count() }));
    }

    public async Task<AdminDeliveryDto> ReadAdminDeliveryAsync(string receiptId, CancellationToken ct)
    {
        if (!current.CanSelectForOthers) throw new ReceiptException(403, "Доступно только администратору.");
        var people = await Visible.AsNoTracking().Where(r => r.Id == receiptId)
            .Select(r => new { r.OwnerUserId, People = r.Participants.Select(p => new { p.Id, p.UserId, p.ConfirmedByAdminId }).ToArray() })
            .SingleOrDefaultAsync(ct) ?? throw new ReceiptException(404, "Счёт не найден.");
        var deliveries = await db.Deliveries.AsNoTracking().Where(d => d.ReceiptId == receiptId).ToDictionaryAsync(d => d.ChatId, ct);
        var chatIds = deliveries.Keys.ToArray();
        var unavailable = (await db.Users.AsNoTracking()
            .Where(u => chatIds.Contains(u.Id) && u.WriteAccess == TelegramWriteAccess.Unavailable)
            .Select(u => u.Id).ToArrayAsync(ct)).ToHashSet();
        var summaries = people.People.Where(p => p.ConfirmedByAdminId > 0 && deliveries.ContainsKey(p.ConfirmedByAdminId.Value))
            .Select(p => p.ConfirmedByAdminId!.Value).ToHashSet();
        if (deliveries.ContainsKey(people.OwnerUserId) && summaries.Count == 0) summaries.Add(people.OwnerUserId);
        ReceiptDeliveryStatus Status(long? chatId)
        {
            if (chatId is null || chatId <= 0 && !deliveries.ContainsKey(chatId.Value)) return new("unlinked");
            var status = deliveries.GetValueOrDefault(chatId.Value) switch
            {
                { Pending: > 0 } when unavailable.Contains(chatId.Value) => "unavailable",
                { Pending: > 0 } => "pending",
                { Failed: > 0 } => "failed",
                not null => "sent",
                _ => "unknown"
            };
            return new(status, summaries.Contains(chatId.Value));
        }
        var separateSummary = summaries.Contains(current.Id) && people.People.All(p => p.UserId != current.Id);
        return new(people.People.ToDictionary(p => p.Id, p => Status(p.UserId)), separateSummary ? Status(current.Id) : null);
    }

    public async Task<SettlementMessages.Summary[]> ReadAdminSettlementFromChat(string receiptId, long chatUserId, CancellationToken ct)
    {
        var entity = await Graph.AsNoTracking().SingleOrDefaultAsync(r => r.Id == receiptId &&
            r.Participants.Any(p => p.ConfirmedByAdminId == chatUserId), ct)
            ?? throw new ReceiptException(404, "Сводка по этому счёту недоступна.");
        var receipt = ReceiptMapping.ToDto(entity);
        if (!receipt.IsCompleted) throw new ReceiptException(409, "Счёт ещё не завершён.");
        return AdminSettlement(entity.Participants, receipt, chatUserId).ToArray();
    }

    private static IEnumerable<SettlementMessages.Summary> AdminSettlement(IEnumerable<ParticipantEntity> people, ReceiptDto receipt, long adminId) =>
        SettlementMessages.ForAdmin(receipt, people.Where(p => (p.ConfirmedByAdminId ?? p.UserId) == adminId)
            .Select(p => p.Id).ToArray());

    public async Task<ReceiptDto> IdentifyOwnerAsync(string receiptId, string personId, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Та же блокировка, что при принятии приглашения: место может занять только один аккаунт.
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM receipts WHERE \"Id\" = {receiptId} FOR UPDATE", ct);
        var entity = await Graph.SingleOrDefaultAsync(r => r.Id == receiptId && r.OwnerUserId == current.Id, ct)
            ?? throw new ReceiptException(404, "Счёт не найден.");
        var person = entity.Participants.SingleOrDefault(p => p.Id == personId)
            ?? throw new ReceiptException(404, "Участник не найден.");
        var changed = person.UserId != current.Id;
        if (changed)
        {
            if (person.AddedLocally || person.Finished || person.UserId.HasValue || entity.Participants.Any(p => p.UserId == current.Id))
                throw new ReceiptException(409, "Место уже закреплено. Обновите чек.");
            person.UserId = current.Id;
            person.InviteHash = null;
            person.InviteExpiresAt = null;
            entity.Revision++;
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        if (changed && updates is not null) await updates.PublishAsync(receiptId);
        return View(entity);
    }

    public Task<ReceiptSummaryDto[]> ListAsync(CancellationToken ct = default)
    {
        var visible = Visible.AsNoTracking();
        var cards = from x in visible
                    // Сумма распределена, когда по каждой ненулевой строке начислена полная стоимость.
                    let completed = x.Items.Any() && x.Participants.Any() && x.Participants.All(p => p.Finished) &&
                        x.Items.All(i => i.Amount == 0 || (i.ByPortion
                            ? i.Amount / i.Quantity * i.Assignments.Sum(a => (long)a.Count) == i.Amount
                            : i.Assignments.Any()))
                    orderby x.CreatedAt descending, x.Id
                    select new ReceiptSummaryDto(x.Id, x.Title, x.CreatedAt, x.Participants.Count,
                        x.Items.Count, x.Items.Sum(i => i.Amount), x.OwnerUserId == current.Id, x.InstanceId, x.Revision)
                    {
                        IsCompleted = completed, Category = x.Category
                    };
        return cards.ToArrayAsync(ct);
    }

    public async Task DeleteReceiptAsync(string id, ChangeRequest version, CancellationToken ct = default)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Внешние ключи PostgreSQL в том же DELETE удаляют позиции, участников и назначения.
        var owned = db.Receipts.Where(r => r.Id == id && r.OwnerUserId == current.Id);
        // Даём боту сначала передать активные итоги. Отложенные до разрешения
        // сообщения удаляются каскадно вместе со счётом, если владелец его удаляет.
        var activeMessages = db.Messages.Where(m => !db.Users.Any(u =>
            u.Id == m.ChatId && u.WriteAccess == TelegramWriteAccess.Unavailable));
        var removed = await owned.Where(r => r.InstanceId == version.InstanceId && r.Revision == version.Revision &&
            !activeMessages.Any(m => m.ReceiptId == r.Id))
            .ExecuteDeleteAsync(ct);
        if (removed == 0)
        {
            if (await owned.AnyAsync(r => activeMessages.Any(m => m.ReceiptId == r.Id), ct))
                throw new ReceiptException(409, "Бот отправляет итоги. Удалить счёт можно после рассылки.");
            if (await owned.AnyAsync(ct))
                throw new ReceiptException(409, "Счёт изменился. Обновите список и подтвердите удаление ещё раз.");
            throw new ReceiptException(404, "Счёт не найден.");
        }
        db.DeletedReceipts.Add(new() { Id = id });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        if (updates is not null) await updates.PublishAsync(id);
    }

    public Task<ReceiptDto> CreateOwnedAsync(CreateReceiptRequest request, CancellationToken ct = default) =>
        Create(request, true, ct);

    public Task<ReceiptDto> CreateAsync(CreateReceiptRequest request, CancellationToken ct = default) =>
        Create(request, false, ct);

    private async Task<ReceiptDto> Create(CreateReceiptRequest request, bool bindOwner, CancellationToken ct)
    {
        if (current.IsGuest) throw new ReceiptException(403, "Войдите через Telegram или почту, чтобы создать счёт.");
        ValidateCategory(request.Category);
        var title = request.Title?.Trim();
        var rawPhone = string.IsNullOrWhiteSpace(request.PaymentPhone) ? null : request.PaymentPhone.Trim();
        var phone = NormalizePaymentPhone(rawPhone);
        var bank = request.PaymentBank?.Trim();
        var paymentUrl = request.PaymentUrl?.Trim();
        if (paymentUrl != null && (!Uri.TryCreate(paymentUrl, UriKind.Absolute, out var url)
            || url.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(url.Host) || url.UserInfo.Length > 0))
            throw new ReceiptException(400, "Введите HTTPS-ссылку на перевод от вашего банка.");
        var names = request.Participants?.Select(x => x?.Trim() ?? "").ToArray() ?? [];
        if (bindOwner)
        {
            var profile = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == current.Id, ct)
                ?? throw new ReceiptException(403, "Войдите, чтобы создать счёт.");
            names = [ParticipantNames.Resolve(request.OwnerName,
                ParticipantNames.Normalize(profile.Name) ?? ParticipantNames.Normalize(profile.Username))];
        }
        if (request.RequestId is null || request.RequestId == Guid.Empty || string.IsNullOrEmpty(title) || title.Length > 100
            || names.Any(x => x.Length is < 1 or > 100)
            || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)
            throw new ReceiptException(400, "Введите название счёта. Имена участников должны различаться и быть не длиннее 100 символов.");

        // Клиент сохраняет RequestId до успешного ответа. Повтор после потери связи
        // возвращает уже созданный счёт, а не создаёт второй. SQL параметризован.
        var id = request.RequestId.Value.ToString();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({id}, 0))", ct);
        var existing = await Graph.SingleOrDefaultAsync(x => x.Id == id, ct);
        if (existing is not null)
        {
            if (existing.OwnerUserId != current.Id) throw new ReceiptException(404, "Счёт не найден.");
            var sameNames = existing.Participants.Where(p => !p.JoinedBySharedLink && !p.AddedLocally)
                .OrderBy(x => x.Position).Select(x => x.Name).SequenceEqual(names);
            // Повтор запроса может относиться к счёту со старым форматом реквизитов.
            var samePhone = existing.PaymentPhone == rawPhone ||
                (phone is not null && NormalizePaymentPhone(existing.PaymentPhone) == phone);
            if (existing.Title != title || !sameNames || !samePhone || existing.PaymentBank != bank ||
                existing.PaymentUrl != paymentUrl || existing.CreatedCategory != request.Category)
                throw new ReceiptException(409, "Этот запрос уже создал другой счёт. Обновите список.");
            await transaction.CommitAsync(ct);
            return View(existing);
        }
        if (await db.DeletedReceipts.AnyAsync(r => r.Id == id, ct))
            throw new ReceiptException(409, "Этот счёт уже удалён. Создайте новый счёт.");
        if (rawPhone is not null && phone is null)
            throw new ReceiptException(400, "Введите российский мобильный номер, например +7 (999) 123-45-67.");
        var people = names.Select(name => new Participant(Guid.NewGuid().ToString(), name,
            InvitationStore.InitialForName(name))).ToArray();
        var snapshot = new ReceiptDto(people, [], [], ReceiptCalculator.Calculate([], new Dictionary<string, string[]>(), people),
            0, Guid.NewGuid().ToString(), id, title, DateTimeOffset.UtcNow)
        {
            Category = request.Category,
            CategorySource = request.Category.HasValue ? ReceiptCategorySource.Manual : ReceiptCategorySource.Automatic,
            Phrase = ReceiptCategories.Phrase(id, request.Category)
        };
        var entity = ReceiptMapping.Create(snapshot);
        entity.CreatedCategory = request.Category;
        entity.OwnerUserId = current.Id;
        entity.SharedInviteToken = InvitationStore.NewSharedToken();
        if (bindOwner) entity.Participants[0].UserId = current.Id;
        entity.PaymentPhone = phone;
        entity.PaymentBank = bank;
        entity.PaymentUrl = paymentUrl;
        db.Receipts.Add(entity);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return View(entity);
    }

    private static void ValidateCategory(ReceiptCategory? category)
    {
        if (category is { } value && !Enum.IsDefined(value))
            throw new ReceiptException(400, "Выберите категорию из списка.");
    }

    private static string? NormalizePaymentPhone(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone) || phone.Length > 32) return null;
        var compact = Regex.Replace(phone.Trim(), @"[ ()\u00a0\u202f-]", "");
        var match = Regex.Match(compact, @"\A(?:\+?7|8)?(9[0-9]{9})\z");
        return match.Success ? "+7" + match.Groups[1].Value : null;
    }
    public static async Task InitializeAsync(ExpensesDbContext db, ReceiptDto? import = null, CancellationToken ct = default)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Строки ещё может не быть, поэтому начальное создание защищаем advisory lock.
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(74219831)", ct);
        // После удаления последнего чека перезапуск должен оставить список пустым.
        if (!await db.Receipts.AnyAsync(ct) && !await db.DeletedReceipts.AnyAsync(ct))
        {
            var snapshot = import ?? new ReceiptState().Read();
            var entity = ReceiptMapping.Create(snapshot);
            entity.OwnerUserId = -1;
            db.Receipts.Add(entity);
            await db.SaveChangesAsync(ct);
        }
        else if (import is not null)
            throw new InvalidOperationException("Импорт разрешён только в пустую базу; существующий чек не изменён.");
        await transaction.CommitAsync(ct);
    }
}
