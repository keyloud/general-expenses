using System.Globalization;
using System.Text;

namespace GeneralExpenses.Api;

public static class SettlementMessages
{
    private static string Money(long kopecks) => (kopecks / 100m).ToString("N2", CultureInfo.GetCultureInfo("ru-RU")) + " ₽";

    public static IEnumerable<string> ForAdmin(ReceiptDto receipt, string[] personIds)
    {
        var header = $"Расчёт по счёту «{receipt.Title}»";
        var message = new StringBuilder(header);
        foreach (var person in receipt.Participants.Where(p => personIds.Contains(p.Id)))
        {
            var heading = $"\n\n{person.Name} — {Money(receipt.Result.Totals[person.Id])}";
            if (message.Length + heading.Length > 3900)
            {
                yield return message.ToString();
                message = new StringBuilder(header);
            }
            message.Append(heading);
            foreach (var line in ReceiptCalculator.Lines(receipt, person.Id))
            {
                var text = $"\n• {line.Name} · {line.Share} — {Money(line.Amount)}";
                if (message.Length + text.Length > 3900)
                {
                    yield return message.ToString();
                    message = new StringBuilder(header).Append(heading);
                }
                message.Append(text);
            }
        }
        var total = personIds.Sum(id => receipt.Result.Totals[id]);
        yield return message.Append($"\n\nИтого по участникам: {Money(total)}").ToString();
    }

    public static IEnumerable<string> For(ReceiptDto receipt, string personId, bool owner, string recipient,
        string? phone, string? bank, bool hasPaymentLink)
    {
        static string Escape(string value) => System.Net.WebUtility.HtmlEncode(value);
        var person = receipt.Participants.Single(p => p.Id == personId);
        var label = owner ? "Ваша доля" : "К оплате";
        var title = $"🍽 <b>Поровну</b>\nСчёт: <b>{Escape(receipt.Title)}</b>";
        var header = $"{title}\n\n👤 <b>{Escape(person.Name)}</b>\n💰 <b>{label}: {Money(receipt.Result.Totals[personId])}</b>\n\n<b>Ваши позиции:</b>";
        var message = new StringBuilder(header);
        var lines = ReceiptCalculator.Lines(receipt, personId);
        foreach (var line in lines)
        {
            var share = line.Share switch
            {
                "1/1 части" or "1 шт." or "1 порц." => "",
                _ => " · " + line.Share.Replace(" части", " порции")
            };
            var text = $"\n• {Escape(line.Name)}{share} — {Money(line.Amount)}";
            if (message.Length + text.Length > 3900)
            {
                yield return message.ToString();
                message = new StringBuilder(header);
            }
            message.Append(text);
        }
        if (lines.Length == 0) message.Append("\nВы не выбирали позиций.");
        if (!owner && receipt.Result.Totals[personId] > 0)
        {
            var footer = new StringBuilder($"\n\n📲 <b>Получатель:</b> {Escape(recipient)}");
            if (!string.IsNullOrWhiteSpace(phone)) footer.Append($"\n📱 <b>Телефон:</b> <code>{Escape(phone)}</code>");
            if (!string.IsNullOrWhiteSpace(bank)) footer.Append($"\n🏦 <b>Банк:</b> {Escape(bank)}");
            if (!string.IsNullOrWhiteSpace(phone))
                footer.Append(hasPaymentLink
                    ? "\n\nЕсли оплата через кнопку недоступна — скопируйте номер телефона и переведите вручную."
                    : "\n\nСкопируйте номер телефона для перевода.");
            if (message.Length + footer.Length > 3900)
            {
                yield return message.ToString();
                message = new StringBuilder(title);
            }
            message.Append(footer);
        }
        yield return message.ToString();
    }
}
