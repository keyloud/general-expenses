using Microsoft.EntityFrameworkCore;

namespace GeneralExpenses.Api.Data;

public sealed class ExpensesDbContext(DbContextOptions<ExpensesDbContext> options) : DbContext(options)
{
    public DbSet<UserEntity> Users => Set<UserEntity>();
    public DbSet<EmailChallenge> EmailChallenges => Set<EmailChallenge>();
    public DbSet<VkNotificationLink> VkNotificationLinks => Set<VkNotificationLink>();
    public DbSet<ReceiptMessage> Messages => Set<ReceiptMessage>();
    public DbSet<ReceiptDelivery> Deliveries => Set<ReceiptDelivery>();
    public DbSet<ReceiptEntity> Receipts => Set<ReceiptEntity>();
    public DbSet<DeletedReceiptEntity> DeletedReceipts => Set<DeletedReceiptEntity>();
    public DbSet<ReceiptImportEntity> ReceiptImports => Set<ReceiptImportEntity>();
    public DbSet<ReceiptPhotoEntity> Photos => Set<ReceiptPhotoEntity>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<DeletedReceiptEntity>().ToTable("deleted_receipts").HasKey(r => r.Id);
        var import = model.Entity<ReceiptImportEntity>();
        import.ToTable("receipt_imports").HasKey(r => new { r.ReceiptId, r.ImportId });
        import.Property(r => r.PayloadHash).HasMaxLength(64);
        import.HasOne<ReceiptEntity>().WithMany().HasForeignKey(r => r.ReceiptId);
        var photo = model.Entity<ReceiptPhotoEntity>();
        photo.ToTable("receipt_photos").HasKey(p => new { p.ReceiptId, p.Id });
        photo.HasOne<ReceiptEntity>().WithMany().HasForeignKey(p => p.ReceiptId);
        photo.Property(p => p.Id).HasMaxLength(64);
        photo.Property(p => p.Name).HasMaxLength(160);
        photo.Property(p => p.ContentType).HasMaxLength(32);
        photo.HasIndex(p => new { p.ReceiptId, p.Position });
        var message = model.Entity<ReceiptMessage>();
        message.ToTable("receipt_messages");
        message.HasOne<ReceiptEntity>().WithMany().HasForeignKey(m => m.ReceiptId);
        message.HasIndex(m => m.NextAttempt);
        message.Property(m => m.EmailAddress).HasMaxLength(254);
        var delivery = model.Entity<ReceiptDelivery>();
        delivery.ToTable("receipt_deliveries").HasKey(d => new { d.ReceiptId, d.ChatId });
        delivery.HasOne<ReceiptEntity>().WithMany().HasForeignKey(d => d.ReceiptId);
        model.Entity<ItemEntity>().Property(i => i.Quantity).HasDefaultValue(1);
        model.Entity<AssignmentEntity>().Property(a => a.Count).HasDefaultValue(1);
        var user = model.Entity<UserEntity>();
        user.ToTable("users");
        user.HasKey(x => x.Id);
        user.Property(x => x.Id).ValueGeneratedNever();
        user.Property(x => x.Name).HasMaxLength(256);
        user.Property(x => x.Username).HasMaxLength(64);
        user.Property(x => x.Email).HasMaxLength(254);
        user.HasIndex(x => x.Email).IsUnique();
        user.Property(x => x.WriteAccess).HasDefaultValue(TelegramWriteAccess.Unknown);
        // Старые счета принадлежат этому аккаунту, а не первому посетителю Telegram.
        user.HasData(new UserEntity { Id = -1, Name = "Локальный разработчик" });
        var challenge = model.Entity<EmailChallenge>();
        challenge.ToTable("email_challenges").HasKey(x => x.Email);
        challenge.Property(x => x.Email).HasMaxLength(254);
        var vk = model.Entity<VkNotificationLink>();
        vk.ToTable("vk_notification_links").HasKey(x => x.UserId);
        vk.Property(x => x.TokenHash).HasMaxLength(64);
        vk.HasIndex(x => x.TokenHash).IsUnique();

        var receipt = model.Entity<ReceiptEntity>();
        receipt.Property(x => x.OwnerUserId).HasDefaultValue(-1L);
        receipt.Property(x => x.SharedInviteToken).HasMaxLength(48);
        receipt.HasIndex(x => x.SharedInviteToken).IsUnique();
        receipt.HasOne<UserEntity>().WithMany().HasForeignKey(x => x.OwnerUserId).OnDelete(DeleteBehavior.Restrict);
        receipt.ToTable("receipts"); // Настраиваем таблицу
        receipt.HasKey(x => x.Id); // Настраиваем первичный ключ
        receipt.Property(x => x.Title).HasMaxLength(100).HasDefaultValue("Ужин с друзьями"); // Настраиваем столбец с ограничением длины и значением по умолчанию
        receipt.Property(x => x.Phrase).HasMaxLength(100);
        receipt.Property(x => x.CategorySource).HasDefaultValue(ReceiptCategorySource.Automatic);
        receipt.HasIndex(x => new { x.Category, x.CategorySource });
        receipt.Property(x => x.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP"); // Настраиваем столбец с значением по умолчанию в виде текущей временной метки
        receipt.HasIndex(x => x.CreatedAt); // Настраиваем индекс по столбцу CreatedAt для ускорения поиска
        receipt.Property(x => x.Revision).IsConcurrencyToken(); // Настраиваем столбец Revision как токен конкурентного доступа для предотвращения конфликтов при параллельных изменениях
        receipt.HasMany(x => x.Participants).WithOne().HasForeignKey(x => x.ReceiptId); // Настраиваем отношение "один ко многим" между ReceiptEntity и ParticipantEntity, где ReceiptId является внешним ключом в таблице participants
        receipt.HasMany(x => x.Items).WithOne().HasForeignKey(x => x.ReceiptId); // Настраиваем отношение "один ко многим" между ReceiptEntity и ItemEntity, где ReceiptId является внешним ключом в таблице items

        var person = model.Entity<ParticipantEntity>();
        person.HasOne<UserEntity>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        person.HasIndex(x => new { x.ReceiptId, x.UserId }).IsUnique();
        person.Property(x => x.InviteHash).HasMaxLength(64);
        person.Property(x => x.NotificationChannel).HasMaxLength(10);
        person.HasIndex(x => x.InviteHash).IsUnique();
        person.ToTable("participants"); // Настраиваем таблицу participants
        person.HasKey(x => new { x.ReceiptId, x.Id }); // Настраиваем составной первичный ключ, состоящий из ReceiptId и Id
        person.Property(x => x.Name).HasMaxLength(100);
        person.Property(x => x.Initial).HasMaxLength(10);

        var item = model.Entity<ItemEntity>();
        item.ToTable("items", table => table.HasCheckConstraint("ck_item_amount",
            "\"Amount\" BETWEEN 0 AND 100000000 AND (\"Amount\" > 0 OR \"IsImported\")"));
        item.HasKey(x => new { x.ReceiptId, x.Id });
        item.Property(x => x.Name).HasMaxLength(100);
        item.Property(x => x.PurchaseQuantity).HasPrecision(15, 6);
        item.Property(x => x.PurchaseUnit).HasMaxLength(16);
        item.HasMany(x => x.Assignments).WithOne().HasForeignKey(x => new { x.ReceiptId, x.ItemId });

        var assignment = model.Entity<AssignmentEntity>();
        assignment.ToTable("assignments");
        assignment.HasKey(x => new { x.ReceiptId, x.ItemId, x.ParticipantId });
        assignment.HasOne<ParticipantEntity>().WithMany().HasForeignKey(x => new { x.ReceiptId, Id = x.ParticipantId });
        // Составные ключи не позволят связать блюдо одного чека с участником другого.
    }
}
