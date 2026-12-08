namespace GeneralExpenses.Api.Data;

// Сущности БД отделены от DTO: они описывают строки таблиц и отношения между ними.
// Telegram ID помещается в long. -1 зарезервирован за локальным учебным аккаунтом.
public sealed class UserEntity
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string? Username { get; set; }
    public string? Email { get; set; }
    public TelegramWriteAccess WriteAccess { get; set; }
    public DateTimeOffset? WriteAccessObservedAt { get; set; }
    public DateTimeOffset? WriteAccessChangedAt { get; set; }
}

public sealed class EmailChallenge
{
    public string Email { get; set; } = "";
    public string ProtectedCode { get; set; } = "";
    public DateTimeOffset SentAt { get; set; }
    public int Attempts { get; set; }
}
public sealed class VkNotificationLink
{
    public long UserId { get; set; }
    public string TokenHash { get; set; } = "";
    public long? RecipientId { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}

public enum TelegramWriteAccess { Unknown, Allowed, Unavailable }
public sealed class ReceiptEntity
{
    public string Id { get; set; } = "demo";
    public string? SharedInviteToken { get; set; }
    public string? PaymentPhone { get; set; }
    public string? PaymentBank { get; set; }
    public string? PaymentUrl { get; set; }
    public long OwnerUserId { get; set; } = -1;
    public string Title { get; set; } = "Ужин с друзьями";
    public ReceiptCategory? Category { get; set; }
    public ReceiptCategorySource CategorySource { get; set; }
    // Исходный выбор нужен для повторов создания с тем же RequestId.
    public ReceiptCategory? CreatedCategory { get; set; }
    public ReceiptCategory? RecognizedCategory { get; set; }
    public string? Phrase { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string InstanceId { get; set; } = Guid.NewGuid().ToString();
    public long Revision { get; set; }
    public List<ParticipantEntity> Participants { get; set; } = [];
    public List<ItemEntity> Items { get; set; } = [];
}
// Храним только ID, чтобы повтор старого запроса создания не воскресил удалённый чек.
public sealed class DeletedReceiptEntity
{
    public required string Id { get; init; }
}

// Храним идентификатор операции, чтобы повтор после потери ответа не удвоил позиции.
public sealed class ReceiptImportEntity
{
    public required string ReceiptId { get; init; }
    public Guid ImportId { get; init; }
    public required string PayloadHash { get; init; }
}

public sealed class ReceiptPhotoEntity
{
    public required string ReceiptId { get; init; }
    // Хеш содержимого не даёт сохранить одинаковый снимок повторно.
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string ContentType { get; init; }
    public required byte[] Data { get; init; }
    public long Position { get; init; }
}

public sealed class ParticipantEntity
{
    public bool Finished { get; set; }
    // При подтверждении за участника итог получает администратор из серверной сессии.
    public long? ConfirmedByAdminId { get; set; }
    // Имя для расчёта существует до того, как участник примет приглашение.
    public long? UserId { get; set; }
    public string? InviteHash { get; set; }
    public bool JoinedBySharedLink { get; set; }
    public bool AddedLocally { get; set; }
    public string? NotificationChannel { get; set; }
    public long? VkRecipientId { get; set; }
    public DateTimeOffset? InviteExpiresAt { get; set; }
    public string ReceiptId { get; set; } = "demo";
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Initial { get; set; } = "";
    public int Position { get; set; }
}
public sealed class ItemEntity
{
    public int Quantity { get; set; } = 1;
    public decimal? PurchaseQuantity { get; set; }
    public string? PurchaseUnit { get; set; }
    public long? PurchaseUnitAmount { get; set; }
    public bool IsImported { get; set; }
    public bool ByPortion { get; set; }
    public string ReceiptId { get; set; } = "demo";
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Detail { get; set; } = "";
    public long Amount { get; set; }
    public int Position { get; set; }
    public List<AssignmentEntity> Assignments { get; set; } = [];
}
public sealed class AssignmentEntity
{
    public int Count { get; set; } = 1;
    public string ReceiptId { get; set; } = "demo";
    public string ItemId { get; set; } = "";
    public string ParticipantId { get; set; } = "";
}

// Снимок личного итога сохраняется вместе с подтверждением чека.
public sealed class ReceiptMessage
{
    public long Id { get; set; }
    public required string ReceiptId { get; set; }
    public long ChatId { get; set; }
    public required string Text { get; set; }
    public string? EmailAddress { get; set; }
    public long? VkRecipientId { get; set; }
    public string? ParseMode { get; set; }
    public string? PaymentUrl { get; set; }
    public string? OwnerLink { get; set; }
    public DateTimeOffset NextAttempt { get; set; }
}

public sealed class ReceiptDelivery
{
    public required string ReceiptId { get; init; }
    public long ChatId { get; init; }
    public int Pending { get; set; }
    public int Failed { get; set; }
}
