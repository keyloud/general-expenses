using GeneralExpenses.Api;
using GeneralExpenses.Api.Data;
using Microsoft.EntityFrameworkCore;
using Xunit;

public sealed partial class PostgresTests
{
    [PostgresFact]
    public async Task OriginalPhotosAreSavedWithItemsAndSharedOnlyWithReceiptParticipants()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.Context();
        db.Users.AddRange(new UserEntity { Id = 101, Name = "Автор" }, new UserEntity { Id = 202, Name = "Гость" });
        await db.SaveChangesAsync();
        var owner = new ReceiptStore(db, new TestUser(101));
        var receipt = await owner.CreateAsync(new() { RequestId = Guid.NewGuid(), Title = "Обед", Participants = ["Гость"] });
        var code = await new InvitationStore(db, new TestUser(101)).Issue(receipt.Id, receipt.Participants[0].Id, default);
        await new InvitationStore(db, new TestUser(202)).Accept(code.Token, default);
        receipt = await database.Run(s => s.ReadAsync(receiptId: receipt.Id), 101);
        var id = receipt.Id;
        var top = new ReceiptPhotoUpload("начало.jpg", "image/jpeg", [1, 2]);
        var bottom = new ReceiptPhotoUpload("итог.jpg", "image/jpeg", [3, 4]);
        ImportItemsRequest Import(long version) => new() { ImportId = Guid.Parse("e7cd354f-7e53-4971-8cbd-4d083affd2ce"),
            InstanceId = receipt.InstanceId, Revision = version, Items = [new("Чай", 12500, 1, false)] };

        Assert.Equal(409, (await Assert.ThrowsAsync<ReceiptException>(() =>
            database.Run(s => s.ImportAsync(id, Import(receipt.Revision - 1), default, [top, bottom]), 101))).Status);
        Assert.Empty(await owner.ListPhotosAsync(id, default));
        var saved = await database.Run(s => s.ImportAsync(id, Import(receipt.Revision), default, [top, bottom]), 101);
        await database.Run(s => s.ImportAsync(id, Import(receipt.Revision), default, [top, bottom]), 101);
        Assert.Single(saved.Items);
        var guest = new ReceiptStore(db, new TestUser(202));
        Assert.Equal(new[] { top.Name, bottom.Name }, (await guest.ListPhotosAsync(id, default)).Select(photo => photo.Name));
        Assert.Equal(bottom.Data, (await guest.ReadPhotoAsync(id, bottom.Id, default)).Data);
        Assert.Equal(403, (await Assert.ThrowsAsync<ReceiptException>(() => guest.AttachPhotosAsync(id, [top], default))).Status);
        var stranger = new ReceiptStore(db, new TestUser(303, true));
        Assert.Equal(404, (await Assert.ThrowsAsync<ReceiptException>(() => stranger.ReadPhotoAsync(id, bottom.Id, default))).Status);

        var original = new ReceiptPhotoUpload("оригинал.png", "image/png", [5, 6]);
        await Task.WhenAll(new[] { 1, 2 }.Select(async _ =>
        {
            await using var context = database.Context();
            await new ReceiptStore(context, new TestUser(101)).AttachPhotosAsync(id, [top, original], default);
        }));
        Assert.Equal(new[] { top.Name, bottom.Name, original.Name },
            (await guest.ListPhotosAsync(id, default)).Select(photo => photo.Name));
        await owner.DeleteReceiptAsync(id, Version(saved));
        Assert.Empty(await db.Photos.Where(photo => photo.ReceiptId == id).ToArrayAsync());
    }

    [PostgresFact]
    public async Task ReceiptImportIsAtomicAndRepeatingTheRequestDoesNotDuplicateItems()
    {
        await using var database = await TestDatabase.CreateAsync();
        var before = await database.Run(store => store.ReadAsync());
        var id = Guid.NewGuid();
        var first = new ImportedItem("Пиво", 64000, 2, true);
        var second = new ImportedItem("Пицца", 85000, 1, false);
        ImportItemsRequest Import(params ImportedItem[] items) => new()
        {
            InstanceId = before.InstanceId, Revision = before.Revision, ImportId = id, Items = items,
        };

        await Assert.ThrowsAsync<ReceiptException>(() => database.Run(store =>
            store.ImportAsync(before.Id, Import(first, second with { Amount = -1 }), default)));
        Assert.Equal(before.Items.Length, (await database.Run(store => store.ReadAsync())).Items.Length);

        var request = Import(first, second);
        var saved = await database.Run(store => store.ImportAsync(before.Id, request, default));
        var repeated = await database.Run(store => store.ImportAsync(before.Id, request, default));
        Assert.Equal(before.Revision + 1, repeated.Revision);
        Assert.Equal(saved.Items.Select(item => item.Id), repeated.Items.Select(item => item.Id));
        Assert.Equal(new[] { "Пиво", "Пицца" }, repeated.Items.TakeLast(2).Select(item => item.Name));
        Assert.All(repeated.Items.TakeLast(2), item => Assert.Empty(repeated.Assignments[item.Id]));
        Assert.Equal(before.Result.Unassigned + 149000, repeated.Result.Unassigned);

        var weight = new ImportItemsRequest
        {
            InstanceId = repeated.InstanceId, Revision = repeated.Revision, ImportId = Guid.NewGuid(),
            Items = [new("Сыр", 12601, 1, true, .420m, "кг", 30000), new("Пробник", 0, 1, true)],
        };
        var badWeight = new ImportItemsRequest
        {
            InstanceId = weight.InstanceId, Revision = weight.Revision, ImportId = weight.ImportId,
            Items = [weight.Items![0]! with { Quantity = 2, Amount = 12600 }],
        };
        await Assert.ThrowsAsync<ReceiptException>(() => database.Run(store => store.ImportAsync(before.Id, badWeight, default)));
        await database.Run(store => store.ImportAsync(before.Id, weight, default));
        var loaded = await database.Run(store => store.ReadAsync());
        var cheese = loaded.Items[^2];
        Assert.Equal(.420m, cheese.PurchaseQuantity);
        Assert.Equal("кг", cheese.PurchaseUnit);
        Assert.Equal(30000, cheese.PurchaseUnitAmount);
        Assert.Equal(12601, cheese.Amount);
        Assert.True(cheese.ByPortion);
        Assert.Equal(1, cheese.Quantity);
        Assert.Equal(0, loaded.Items[^1].Amount);
        Assert.True(loaded.Items[^1].ByPortion);

        var selected = await database.Run(store => store.SelectAsync(cheese.Id, "anya", new SelectionRequest
        {
            InstanceId = loaded.InstanceId, Revision = loaded.Revision, Count = 1, Selected = true, AdminMode = true,
        }, receiptId: loaded.Id));
        Assert.Equal(12601, selected.Result.Totals["anya"]);
        Assert.Equal(new PersonalLine(cheese.Id, "Сыр", "1 порц.", 12601), Assert.Single(ReceiptCalculator.Lines(selected, "anya")));
    }
}
