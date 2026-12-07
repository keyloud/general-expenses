using GeneralExpenses.Api;
using Xunit;

public sealed class SettlementMessageTests
{
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public void PersonalSettlementShowsTransferHintOnlyWhenBothPaymentOptionsExist(
        bool hasPaymentLink, bool hasPhone, bool showHint)
    {
        var receipt = CreateReceipt([new("bread", "Хлеб <&>", "", 12000)]);
        var snapshot = Assert.Single(SettlementMessages.For(receipt, "guest", false, "Аня <&>",
            hasPhone ? "+79991234567" : null, "Т-Банк", hasPaymentLink));
        var oldSnapshot = System.Text.Json.JsonSerializer.SerializeToNode(snapshot)!.AsObject();
        oldSnapshot["Phrase"] = "Каждому своё. Всем удобно.";
        snapshot = SettlementMessages.Read(oldSnapshot.ToJsonString());
        var text = SettlementMessages.Render(snapshot, rich: false);
        var rich = SettlementMessages.Render(snapshot, rich: true);

        Assert.StartsWith("<b>🧾 Расчёт завершён</b>\n\n<b>Ужин &amp; чай</b>\nБорис\nВаш итог к переводу\n<b>120,00 ₽</b>", text);
        Assert.Contains("<b>Ваши позиции · 1</b>\n<blockquote>Хлеб &lt;&amp;&gt; · — · 120,00 ₽</blockquote>", text);
        Assert.StartsWith("<h4>🧾 Расчёт завершён ✓</h4><h2>Ужин &amp; чай</h2><p>Борис, ваш итог к переводу</p><h1>120,00 ₽</h1><hr>", rich);
        Assert.Contains("<tr><th align=\"left\">Позиция</th><th align=\"center\">Кол-во</th><th align=\"right\">Сумма, ₽</th></tr>", rich);
        Assert.Contains("<tr><td align=\"left\">Хлеб &lt;&amp;&gt;</td><td align=\"center\">—</td><td align=\"right\">120,00</td></tr>", rich);
        Assert.Contains("<tr><td align=\"left\"><b>Итого</b></td><td></td><td align=\"right\"><b>120,00</b></td></tr></table>", rich);
        Assert.DoesNotContain("<blockquote", rich);
        Assert.DoesNotContain("<footer>", rich);
        Assert.DoesNotMatch("<(h1|h2|h4|hr|table|details|footer)\\b", text);
        foreach (var html in new[] { text, rich })
        {
            Assert.Contains("👤 Получатель: <b>Аня &lt;&amp;&gt;</b>", html);
            Assert.Contains("🏦 Банк: <b>Т-Банк</b>", html);
            Assert.Equal(hasPhone, html.Contains("📱 Телефон: <code>+79991234567</code>"));
            Assert.Equal(showHint, html.Contains("Если кнопка недоступна, переведите по номеру телефона."));
            Assert.DoesNotContain("Поровну", html);
            Assert.DoesNotContain("Каждому своё. Всем удобно.", html);
        }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(5, false)]
    [InlineData(6, true)]
    public void PersonalSettlementCollapsesOnlyAfterFivePositions(int count, bool expandable)
    {
        var positions = Enumerable.Range(1, count)
            .Select(i => new SettlementMessages.Position($"Позиция {i} · ½ порции", 12345)).ToArray();
        var snapshot = new SettlementMessages.Personal("Ужин", "Анютка", 214500, false, count, positions,
            new("Виталий", "+79991234567", "Т-Банк", true));
        var rich = SettlementMessages.Render(snapshot, rich: true);
        var plain = SettlementMessages.Render(snapshot, rich: false);

        Assert.Contains(expandable ? $"<details><summary>Ваши позиции · {count}</summary>" : $"<p><b>Ваши позиции · {count}</b></p>", rich);
        Assert.Equal(expandable, rich.Contains("<details>"));
        Assert.DoesNotContain("<details open", rich);
        Assert.Contains("<table bordered striped compact>", rich);
        Assert.Contains("<b>2\u00a0145,00</b></td></tr></table>", rich);
        Assert.Contains(expandable ? "</table></details><hr><h4>Реквизиты" : "</table><hr><h4>Реквизиты", rich);
        Assert.Equal(count + 2, rich.Split("<tr>").Length - 1);
        Assert.Equal(expandable, plain.Contains("<blockquote expandable>"));
        Assert.DoesNotContain("<table", plain);
        Assert.DoesNotContain("<details", plain);
    }

    [Fact]
    public void PersonalSettlementWithoutPaymentDetailsShowsOnlyThePayee()
    {
        var receipt = CreateReceipt([new("bread", "Хлеб", "", 12000)]);
        var snapshot = Assert.Single(SettlementMessages.For(receipt, "guest", false, "Аня", null, null, false));
        var text = SettlementMessages.Render(snapshot, rich: false);

        Assert.Contains("Получатель: <b>Аня</b>", text);
        Assert.DoesNotContain("Банк:", text);
        Assert.DoesNotContain("Телефон:", text);
        Assert.DoesNotContain("переведите по номеру телефона", text);
    }

    [Fact]
    public void LongPersonalSettlementKeepsTheTotalAndShowsDetailsOnce()
    {
        var items = Enumerable.Range(1, 150)
            .Select(i => new ReceiptItem(i.ToString(), $"Позиция {i} " + new string('я', 85), "", 100))
            .ToArray();
        var receipt = CreateReceipt(items);
        var snapshots = SettlementMessages.For(receipt, "guest", false, "Аня", "+79991234567", null, true).ToArray();
        var messages = snapshots.Select(part => SettlementMessages.Render(part, rich: false)).ToArray();

        Assert.True(messages.Length > 1);
        Assert.All(messages, part =>
        {
            Assert.True(part.Length <= 3900);
            Assert.Contains("Ваш итог к переводу\n<b>150,00 ₽</b>", part);
            Assert.Equal(1, part.Split("<blockquote expandable>").Length - 1);
        });
        Assert.Equal(150, messages.Sum(part => part.Split(" · 1,00 ₽").Length - 1));
        Assert.Equal(items.Select(item => item.Name), snapshots.SelectMany(part => part.Positions).Select(position => position.Name));
        Assert.All(snapshots, part =>
        {
            var rich = SettlementMessages.Render(part, rich: true);
            Assert.Contains($"<summary>Ваши позиции · {part.Positions.Length}</summary>", rich);
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(rich) < 32768);
            Assert.True(part.Positions.Length + 20 < 500);
        });
        Assert.Single(messages, part => part.Contains("Получатель:"));
        var ownerMessages = SettlementMessages.For(receipt, "guest", true, "Аня", "+79991234567", "Т-Банк", true);
        Assert.All(ownerMessages, part => Assert.Null(part.Payment));

        var summaries = SettlementMessages.ForAdmin(receipt, ["guest"]).ToArray();
        Assert.True(summaries.Length > 1);
        Assert.Equal(items.Select(item => item.Name), summaries.SelectMany(part => Assert.Single(part.Sections).Positions)
            .Select(position => position.Name));
        Assert.All(summaries, part =>
        {
            Assert.Equal(15000, part.Amount);
            Assert.Contains("<details><summary>Позиции", SettlementMessages.Render(part, rich: true));
            Assert.True(SettlementMessages.Render(part, rich: false).Length <= 3900);
        });
    }

    [Theory]
    [InlineData(ReceiptCategory.Other, "🧾")]
    [InlineData(ReceiptCategory.Restaurant, "🍽️")]
    [InlineData(ReceiptCategory.Retail, "🛒")]
    [InlineData(ReceiptCategory.Bar, "🍻")]
    [InlineData(ReceiptCategory.Travel, "✈️")]
    [InlineData(ReceiptCategory.HomeAndRepair, "🛠️")]
    [InlineData(ReceiptCategory.Entertainment, "🎉")]
    public void PersonalTablesKeepAmountsAndUseOnlyTheirShareOfThePurchase(ReceiptCategory category, string emoji)
    {
        Participant[] people = [new("guest", "Аня", "А"), new("owner", "Борис", "Б"), new("third", "Вика", "В")];
        ReceiptItem[] items =
        [
            new("water", "Вода 500 мл", "", 36000, 6, true, new() { ["guest"] = 2, ["owner"] = 4 }, 6, "шт", IsImported: true),
            new("meat", "Филе", "", 36000, 1, true, new() { ["guest"] = 1 }, .8m, "кг", IsImported: true),
            new("juice", "Сок", "", 30000, PurchaseQuantity: 3m, PurchaseUnit: "л", IsImported: true),
            new("pizza", "Пицца", "", 84000, PurchaseQuantity: 1m, PurchaseUnit: "порц", IsImported: true),
            new("gift", "Общий подарок", "", 299999),
            new("unknown", "Товар", "", 5000, IsImported: true),
        ];
        var assignments = new Dictionary<string, string[]>
        {
            ["water"] = ["guest", "owner"], ["meat"] = ["guest"], ["juice"] = ["guest", "owner"],
            ["pizza"] = ["guest", "owner"], ["gift"] = ["guest", "owner", "third"], ["unknown"] = ["guest"]
        };
        var receipt = new ReceiptDto(people, items, assignments, ReceiptCalculator.Calculate(items, assignments, people),
            1, "test", "test-category", "Расходы") { Category = category, Phrase = ReceiptCategories.Phrase("test-category", category) };
        var snapshot = Assert.Single(SettlementMessages.For(receipt, "guest", false, "Борис", null, null, false));
        Assert.Equal(new[] { "2 шт.", "0,8 кг", "1,5 л", "½ порц.", "⅓ доли", "—" }, snapshot.Positions.Select(p => p.Quantity));
        Assert.Equal(new long[] { 12000, 36000, 15000, 42000, 100000, 5000 }, snapshot.Positions.Select(p => p.Amount));
        Assert.Equal(receipt.Result.Totals["guest"], snapshot.Amount);
        var afterRetry = SettlementMessages.Read(SettlementMessages.Save(snapshot));
        Assert.Equal(receipt.Category, afterRetry.Category);
        Assert.StartsWith($"<h4>{emoji} Расчёт завершён", SettlementMessages.Render(afterRetry, rich: true));
    }

    [Theory]
    [InlineData("demo", "Вместе вкуснее. Поровну проще.")]
    [InlineData("1", "Собрались вместе — рассчитались честно.")]
    [InlineData("2", "Хороший вечер. Честный счёт.")]
    public void LegacyReceiptsKeepTheirMiniAppPhrase(string id, string phrase) =>
        Assert.Equal(phrase, ReceiptCategories.LegacyPhrase(id));

    private static ReceiptDto CreateReceipt(ReceiptItem[] items)
    {
        Participant[] people = [new("guest", "Борис", "Б")];
        var assignments = items.ToDictionary(item => item.Id, _ => new[] { "guest" });
        return new(people, items, assignments, ReceiptCalculator.Calculate(items, assignments, people),
            0, "test", Title: "Ужин & чай");
    }
}
