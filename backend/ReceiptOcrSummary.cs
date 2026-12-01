using static GeneralExpenses.Api.ReceiptOcrText;
using static GeneralExpenses.Api.RussianReceiptPatterns;

namespace GeneralExpenses.Api;

internal static class ReceiptOcrSummary
{
    internal enum Kind { Total, Subtotal, Rounding, Adjustment, Metadata }
    internal sealed record Field(Kind Kind, string Label, long? Amount, bool HasSign, bool HasValue);

    public static Field[] Read(string text)
    {
        var labels = SummaryField.Matches(text).Concat(SummaryField.Matches(Label(text)))
            .OrderBy(match => match.Index).ThenByDescending(match => match.Length)
            .DistinctBy(match => match.Index).ToArray();
        if (labels.Length == 0 || labels[0].Index != 0) return [];

        var fields = new List<Field>();
        for (var index = 0; index < labels.Length; index++)
        {
            var match = labels[index];
            var end = index + 1 < labels.Length ? labels[index + 1].Index : text.Length;
            var valueStart = match.Index + match.Length;
            if (valueStart > end) continue;
            var label = text[match.Index..valueStart];
            var value = text[valueStart..end].Trim(' ', ':', '=');
            var kind = Matches(GrandTotal, label) ? Kind.Total :
                Matches(Subtotal, label) ? Kind.Subtotal :
                Matches(Rounding, label) ? Kind.Rounding :
                Matches(Discount, label) ? Kind.Adjustment : Kind.Metadata;
            fields.Add(new(kind, label, ReadMoney(value), value.StartsWith('+') || value.StartsWith('-') ||
                value.StartsWith('−'), value.Length > 0));
        }
        return [.. fields];
    }
}
