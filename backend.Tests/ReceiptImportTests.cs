using GeneralExpenses.Api;
using Xunit;

public sealed partial class PostgresTests
{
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
