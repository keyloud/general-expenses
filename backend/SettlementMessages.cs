using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace GeneralExpenses.Api;

public static class SettlementMessages
{
    public const string PersonalFormat = "personal-v1";
    public const string SummaryFormat = "summary-v1";
    private const int MessageLimit = 3900;
    private const int VisiblePositionLimit = 5;
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    public sealed record Position(string Name, long Amount, string? Quantity = null);
    public sealed record Payment(string Recipient, string? Phone, string? Bank, bool HasLink);
    public sealed record Personal(string Title, string Participant, long Amount, bool IsOwnShare, int PositionCount,
        Position[] Positions, Payment? Payment, string? ContactLink = null, ReceiptCategory? Category = null);
    public sealed record Section(string Participant, long Amount, int PositionCount, Position[] Positions);
    public sealed record Summary(string Title, long Amount, ReceiptCategory? Category, Section[] Sections, string? ContactLink = null);

    private static string MoneyValue(long kopecks) => (kopecks / 100m).ToString("N2", Russian);
    private static string Money(long kopecks) => MoneyValue(kopecks) + " ₽";
    public static string TransferAmount(long kopecks) => (kopecks / 100m).ToString("F2", Russian);
    internal static (string Title, string Body) ForEmail(Personal? personal, Summary? summary)
    {
        static IEnumerable<string> Lines(IEnumerable<Position> positions) => positions.Select(p =>
            p.Name + (p.Quantity is null ? "" : " · " + p.Quantity) + " — " + Money(p.Amount));
        if (personal is not null)
        {
            var lines = new List<string> { personal.Participant, "Ваша доля — " + Money(personal.Amount), "" };
            lines.AddRange(Lines(personal.Positions));
            if (personal.Payment is { } payment)
                lines.AddRange(["", "Получатель — " + payment.Recipient, payment.Bank ?? "", payment.Phone ?? ""]);
            return ("Расчёт по счёту «" + personal.Title + "»", string.Join('\n', lines));
        }
        var sections = summary!.Sections.Select(section => string.Join('\n',
            Lines(section.Positions).Prepend(section.Participant + " — " + Money(section.Amount))));
        return ("Итоги счёта «" + summary.Title + "»", string.Join("\n\n", sections.Append("Итого — " + Money(summary.Amount))));
    }
    public static string Save(Personal message) => JsonSerializer.Serialize(message);
    public static Personal Read(string snapshot) => JsonSerializer.Deserialize<Personal>(snapshot)!;
    public static string Save(Summary message) => JsonSerializer.Serialize(message);
    public static Summary ReadSummary(string snapshot) => JsonSerializer.Deserialize<Summary>(snapshot)!;

    public static IEnumerable<Summary> ForAdmin(ReceiptDto receipt, string[] personIds)
    {
        var snapshot = new Summary(receipt.Title, personIds.Sum(id => receipt.Result.Totals[id]), receipt.Category, []);
        var headerLength = Render(snapshot, rich: false).Length;
        var length = headerLength;
        var sections = new List<Section>();
        foreach (var person in receipt.Participants.Where(p => personIds.Contains(p.Id)))
        {
            var lines = ReceiptCalculator.Lines(receipt, person.Id);
            var section = new Section(person.Name, receipt.Result.Totals[person.Id], lines.Length, []);
            var headingLength = AppendSummarySection(new StringBuilder(), section, rich: false).Length;
            var positions = new List<Position>();
            if (length + headingLength > MessageLimit && sections.Count > 0)
            {
                yield return snapshot with { Sections = sections.ToArray() };
                sections.Clear();
                length = headerLength;
            }
            length += headingLength;
            foreach (var line in lines)
            {
                var position = ToPosition(line);
                var size = PositionText(position).Length + 1;
                if (length + size > MessageLimit && (sections.Count > 0 || positions.Count > 0))
                {
                    if (positions.Count > 0) sections.Add(section with { Positions = positions.ToArray() });
                    yield return snapshot with { Sections = sections.ToArray() };
                    sections.Clear();
                    positions.Clear();
                    length = headerLength + headingLength;
                }
                positions.Add(position);
                length += size;
            }
            sections.Add(section with { Positions = positions.ToArray() });
        }
        yield return snapshot with { Sections = sections.ToArray() };
    }

    public static IEnumerable<Personal> For(ReceiptDto receipt, string personId, bool owner, string recipient,
        string? phone, string? bank, bool hasPaymentLink)
    {
        var person = receipt.Participants.Single(p => p.Id == personId);
        var amount = receipt.Result.Totals[personId];
        var lines = ReceiptCalculator.Lines(receipt, personId);
        var payment = !owner && amount > 0 ? new Payment(recipient,
            string.IsNullOrWhiteSpace(phone) ? null : phone,
            string.IsNullOrWhiteSpace(bank) ? null : bank, hasPaymentLink) : null;
        var snapshot = new Personal(receipt.Title, person.Name, amount, owner, lines.Length, [], payment, Category: receipt.Category);

        // Лимит резервного HTML также держит число строк таблицы ниже лимита Rich Messages.
        var budget = MessageLimit - Render(snapshot, rich: false).Length;
        var remaining = budget;
        var positions = new List<Position>();
        foreach (var line in lines)
        {
            var position = ToPosition(line);
            var length = PositionText(position).Length + 1;
            if (length > remaining && positions.Count > 0)
            {
                yield return snapshot with { Positions = positions.ToArray(), Payment = null };
                positions.Clear();
                remaining = budget;
            }
            positions.Add(position);
            remaining -= length;
        }
        yield return snapshot with { Positions = positions.ToArray() };
    }

    private static Position ToPosition(PersonalLine line) => new(line.Name, line.Amount, QuantityText(line.Quantity));

    private static string QuantityText(PersonalQuantity? quantity)
    {
        if (quantity is null) return "—";
        var (numerator, divisor, unit) = quantity;
        var measure = unit?.TrimEnd('.').ToLowerInvariant() switch
        {
            "шт" => "шт.", "упак" => "упак.", "порц" or "порция" or "порции" => "порц.",
            "м2" => "м²", "м3" => "м³", _ => unit
        };
        var rounded = decimal.Round(numerator / divisor, 6);
        var number = rounded.ToString("0.######", Russian);
        if (measure is "порц." or "доли" && divisor > 1 && numerator < divisor && numerator == decimal.Truncate(numerator))
        {
            number = (numerator, divisor) switch
            {
                (1, 2) or (2, 4) => "½", (1, 3) => "⅓", (2, 3) => "⅔", (1, 4) => "¼", (3, 4) => "¾",
                _ => $"{numerator.ToString(Russian)}/{divisor}"
            };
        }
        else if (rounded * divisor != numerator) number = $"{numerator.ToString(Russian)}/{divisor}";
        return string.IsNullOrWhiteSpace(measure) ? number : $"{number} {measure}";
    }

    private static string PositionText(Position position) =>
        $"{WebUtility.HtmlEncode(position.Name)} · {WebUtility.HtmlEncode(position.Quantity ?? "—")} · {Money(position.Amount)}";

    private static void AppendPositions(StringBuilder result, Section section, bool rich, bool personal)
    {
        var title = $"{(personal ? "Ваши позиции" : "Позиции")} · {section.Positions.Length}";
        var expandable = section.PositionCount > VisiblePositionLimit;
        if (!rich)
        {
            result.Append($"<b>{title}</b>\n");
            result.Append(expandable ? "<blockquote expandable>" : "<blockquote>");
            if (section.Positions.Length == 0) result.Append(personal ? "Вы не выбирали позиций." : "Позиции не выбраны.");
            else result.AppendJoin('\n', section.Positions.Select(PositionText));
            result.Append("</blockquote>");
            return;
        }

        result.Append(expandable ? $"<details><summary>{title}</summary>" : $"<p><b>{title}</b></p>");
        result.Append("<table bordered striped compact><tr><th align=\"left\">Позиция</th><th align=\"center\">Кол-во</th><th align=\"right\">Сумма, ₽</th></tr>");
        foreach (var position in section.Positions)
            result.Append($"<tr><td align=\"left\">{WebUtility.HtmlEncode(position.Name)}</td><td align=\"center\">{WebUtility.HtmlEncode(position.Quantity ?? "—")}</td><td align=\"right\">{MoneyValue(position.Amount)}</td></tr>");
        result.Append($"<tr><td align=\"left\"><b>Итого</b></td><td></td><td align=\"right\"><b>{MoneyValue(section.Amount)}</b></td></tr></table>");
        if (expandable) result.Append("</details>");
    }

    public static string Render(Summary message, bool rich)
    {
        var title = WebUtility.HtmlEncode(message.Title);
        var status = $"{ReceiptCategories.Emoji(message.Category)} Расчёт завершён";
        var amount = Money(message.Amount);
        var result = new StringBuilder(rich
            ? $"<h4>{status} ✓</h4><h2>{title}</h2><p>Итого по участникам</p><h1>{amount}</h1>"
            : $"<b>{status}</b>\n\n<b>{title}</b>\nИтого по участникам: <b>{amount}</b>");
        foreach (var section in message.Sections) AppendSummarySection(result, section, rich);
        if (message.ContactLink is { } link)
        {
            var contact = $"Создатель счёта: {WebUtility.HtmlEncode(link)}";
            result.Append(rich ? $"<hr><p>{contact}</p>" : $"\n\n{contact}");
        }
        return result.ToString();
    }

    private static StringBuilder AppendSummarySection(StringBuilder result, Section section, bool rich)
    {
        var heading = $"{WebUtility.HtmlEncode(section.Participant)} — {Money(section.Amount)}";
        result.Append(rich ? $"<hr><h4>{heading}</h4>" : $"\n\n<b>{heading}</b>\n");
        AppendPositions(result, section, rich, personal: false);
        return result;
    }

    public static string Render(Personal message, bool rich)
    {
        var title = WebUtility.HtmlEncode(message.Title);
        var participant = WebUtility.HtmlEncode(message.Participant);
        var label = message.IsOwnShare ? "Ваша доля" : "Ваш итог к переводу";
        var amount = Money(message.Amount);
        var status = $"{ReceiptCategories.Emoji(message.Category)} Расчёт завершён";
        var result = new StringBuilder(rich
            ? $"<h4>{status} ✓</h4><h2>{title}</h2><p>{participant}, {label.ToLowerInvariant()}</p><h1>{amount}</h1><hr>"
            : $"<b>{status}</b>\n\n<b>{title}</b>\n{participant}\n{label}\n<b>{amount}</b>\n\n");
        AppendPositions(result, new(message.Participant, message.Amount, message.PositionCount, message.Positions), rich, personal: true);

        var details = new List<string>();
        if (message.Payment is { } payment)
        {
            if (!string.IsNullOrWhiteSpace(payment.Recipient))
                details.Add($"👤 Получатель: <b>{WebUtility.HtmlEncode(payment.Recipient)}</b>");
            if (payment.Bank is { } bank) details.Add($"🏦 Банк: <b>{WebUtility.HtmlEncode(bank)}</b>");
            if (payment.Phone is { } phone) details.Add($"📱 Телефон: <code>{WebUtility.HtmlEncode(phone)}</code>");
            if (payment.Phone != null && payment.HasLink)
                details.Add("Если кнопка недоступна, переведите по номеру телефона.");
        }
        if (message.ContactLink is { } link) details.Add($"Создатель счёта: {WebUtility.HtmlEncode(link)}");
        if (details.Count > 0)
        {
            if (rich)
            {
                result.Append("<hr>");
                if (message.Payment is not null) result.Append("<h4>Реквизиты для перевода</h4>");
                foreach (var detail in details) result.Append($"<p>{detail}</p>");
            }
            else result.Append("\n\n").AppendJoin('\n', details);
        }
        return result.ToString();
    }
}
