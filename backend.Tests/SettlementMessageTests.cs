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
        var receipt = CreateReceipt([new("bread", "Хлеб", "", 12000)]);
        var text = Assert.Single(SettlementMessages.For(receipt, "guest", false, "Аня <&>",
            hasPhone ? "+79991234567" : null, "Т-Банк", hasPaymentLink));

        Assert.StartsWith("🍽 <b>Поровну</b> · Ужин &amp; чай\n\n<b>К оплате: 120,00 ₽</b>\nБорис", text);
        Assert.Contains("<b>Ваши позиции</b>\n• Хлеб — 120,00 ₽", text);
        Assert.Contains("<b>Реквизиты для перевода</b>\nПолучатель: Аня &lt;&amp;&gt;\nБанк: Т-Банк", text);
        Assert.Equal(hasPhone, text.Contains("<code>+79991234567</code>"));
        Assert.Equal(showHint, text.Contains("Если кнопка недоступна, переведите по номеру телефона."));
    }

    [Fact]
    public void PersonalSettlementWithoutPaymentDetailsShowsOnlyThePayee()
    {
        var receipt = CreateReceipt([new("bread", "Хлеб", "", 12000)]);
        var text = Assert.Single(SettlementMessages.For(receipt, "guest", false, "Аня", null, null, false));

        Assert.EndsWith("Получатель: Аня", text);
        Assert.DoesNotContain("Реквизиты для перевода", text);
        Assert.DoesNotContain("переведите по номеру телефона", text);
    }

    [Fact]
    public void LongPersonalSettlementKeepsTheTotalAndShowsDetailsOnce()
    {
        var items = Enumerable.Range(1, 150)
            .Select(i => new ReceiptItem(i.ToString(), $"Позиция {i} " + new string('я', 85), "", 100))
            .ToArray();
        var receipt = CreateReceipt(items);
        var messages = SettlementMessages.For(receipt, "guest", false, "Аня", "+79991234567", null, true).ToArray();

        Assert.True(messages.Length > 1);
        Assert.All(messages, part =>
        {
            Assert.True(part.Length <= 3900);
            Assert.Contains("<b>К оплате: 150,00 ₽</b>", part);
        });
        Assert.Equal(150, messages.Sum(part => part.Count(c => c == '•')));
        Assert.Single(messages, part => part.Contains("Реквизиты для перевода"));
        var ownerText = SettlementMessages.For(receipt, "guest", true, "Аня", "+79991234567", "Т-Банк", true);
        Assert.All(ownerText, part => Assert.DoesNotContain("Реквизиты для перевода", part));
    }

    private static ReceiptDto CreateReceipt(ReceiptItem[] items)
    {
        Participant[] people = [new("guest", "Борис", "Б")];
        var assignments = items.ToDictionary(item => item.Id, _ => new[] { "guest" });
        return new(people, items, assignments, ReceiptCalculator.Calculate(items, assignments, people),
            0, "test", Title: "Ужин & чай");
    }
}
