using System.Globalization;
using System.Text.RegularExpressions;
using static GeneralExpenses.Api.RussianReceiptPatterns;

namespace GeneralExpenses.Api;

internal enum ReceiptRowKind
{
    Text, Header, FiscalId, Seller, GrandTotal, Summary, SellerSubtotal, Subtotal, Adjustment, Metadata, NonPurchase
}

internal static partial class ReceiptOcrText
{
    public static ReceiptRowKind Classify(string text, string firstCell)
    {
        var label = Label(text);
        if (Matches(NonPurchase, text)) return ReceiptRowKind.NonPurchase;
        if (Matches(FiscalHeader, text) || Matches(GuestBill, text)) return ReceiptRowKind.Header;
        if (Matches(FiscalId, text)) return ReceiptRowKind.FiscalId;
        if (Matches(SummaryHeading, text)) return ReceiptRowKind.Summary;
        if (Matches(SellerSubtotal, text)) return ReceiptRowKind.SellerSubtotal;
        if (Matches(Subtotal, text)) return ReceiptRowKind.Subtotal;
        if (Matches(GrandTotal, text) || Matches(GrandTotal, firstCell)) return ReceiptRowKind.GrandTotal;
        if (Matches(Discount, text)) return ReceiptRowKind.Adjustment;
        if (Seller.IsMatch(label)) return ReceiptRowKind.Seller;
        return Matches(Payment, text) || Matches(Vat, text) || Matches(HeaderField, text) ||
            Matches(FiscalDetails, text) || Matches(GuestBillField, text) || DateOrTime.IsMatch(text) || Marking.IsMatch(text) ||
            MarkingPayload.IsMatch(text) || Separator.IsMatch(text)
            ? ReceiptRowKind.Metadata : ReceiptRowKind.Text;
    }

    // Основной текст сохраняем. Похожие символы учитываем при сравнении служебных меток,
    // а цифровые подстановки делаем только в токене, уже отведённом под цену или количество.
    public static string Normalize(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    public static bool Matches(Regex pattern, string text) => pattern.IsMatch(text) || pattern.IsMatch(Label(text));

    public static string Label(string text) => text.ToLowerInvariant()
        .Replace('a', 'а').Replace('b', 'в').Replace('c', 'с').Replace('e', 'е')
        .Replace('k', 'к').Replace('m', 'м').Replace('o', 'о').Replace('p', 'р')
        .Replace('r', 'г').Replace('t', 'т').Replace('x', 'х').Replace('y', 'у');

    public static string ProductName(string text) => NonAlcoholic().Replace(
        Volume().Replace(MarkingPrefix.Replace(text, "").Trim(), "$1 л"), "б/а");

    public static string JoinName(string name, string continuation)
    {
        var splitDecimal = name.Length >= 2 && name.EndsWith('.') && char.IsDigit(name[^2]) &&
            char.IsDigit(continuation[0]);
        return ProductName(name + (name.EndsWith('-') || splitDecimal ? "" : " ") + continuation);
    }

    public static long? ReadMoney(string text)
    {
        if (TryReadMoney(text, out var amount)) return amount;
        return NumericOcr().IsMatch(text) && text.Any(char.IsAsciiDigit) &&
            TryReadMoney(NormalizeNumber(text), out amount) ? amount : null;
    }

    public static (decimal? Value, string? Unit) ReadQuantity(string text)
    {
        // Подмена похожих букв допустима в единице количества. Названия товаров не меняем.
        text = PieceOcr().Replace(text, "шт");
        var match = QuantityOnly.Match(text);
        if (!match.Success && QuantityOcr().IsMatch(text) && text.Any(char.IsAsciiDigit))
            match = QuantityOnly.Match(NormalizeNumber(text));
        var number = match.Groups["quantity"].Value.Replace(',', '.');
        return decimal.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) && value > 0
            ? (value, match.Groups["unit"].Success ? match.Groups["unit"].Value.ToLowerInvariant().TrimEnd('.') : null)
            : (null, null);
    }

    public static (decimal? Value, string? Unit) ReadTableQuantity(string text)
    {
        var separator = text.IndexOfAny(['x', 'X', 'х', 'Х', '×', '*']);
        if (separator <= 0) return ReadQuantity(text);

        var (count, countUnit) = ReadQuantity(text[..separator].Trim());
        var (size, sizeUnit) = ReadQuantity(text[(separator + 1)..].Trim());
        if (count is not decimal quantity || quantity != decimal.Truncate(quantity) ||
            countUnit is not null || size is not decimal measure || sizeUnit is null)
            return (null, null);
        if (measure == 1 && sizeUnit == "шт") return (quantity, sizeUnit);
        // Цена в соседней колонке указана за одну порцию указанного объёма.
        var serving = "порц. по " + measure.ToString(CultureInfo.GetCultureInfo("ru-RU")) + " " + sizeUnit;
        return (quantity, serving.Length <= 16 ? serving : "порц.");
    }

    private static string NormalizeNumber(string text) => text.Replace('О', '0').Replace('о', '0')
        .Replace('O', '0').Replace('o', '0').Replace('I', '1').Replace('l', '1')
        .Replace('І', '1').Replace('З', '3').Replace('з', '3');

    [GeneratedRegex(@"^[\dOoОоIlІЗз\s,.₽+=−-]+$")]
    private static partial Regex NumericOcr();
    [GeneratedRegex(@"^[\dOoОоIlІЗз,.]+(?:\s+\p{L}{1,8}\.?)?$")]
    private static partial Regex QuantityOcr();
    [GeneratedRegex(@"(?<=\d|\s)[wшщ][tт]\.?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PieceOcr();
    [GeneratedRegex(@"(\b0[.,][0-9]{1,3})\s*[nлπ]\b", RegexOptions.IgnoreCase)]
    private static partial Regex Volume();
    [GeneratedRegex(@"\b[6б]/[aа]\b(?=\s+0[.,][0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex NonAlcoholic();
}
