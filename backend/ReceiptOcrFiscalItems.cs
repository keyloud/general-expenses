using System.Text.RegularExpressions;
using static GeneralExpenses.Api.ReceiptOcrText;
using static GeneralExpenses.Api.RussianReceiptPatterns;
using Cell = GeneralExpenses.Api.ReceiptOcrParser.Cell;

namespace GeneralExpenses.Api;

internal static partial class ReceiptOcrFiscalItems
{
    public static RecognizedReceiptPhoto? Read(Cell[] cells, double height, long? qrTotal)
    {
        var headers = cells.Where(cell => Matches(FiscalHeader, cell.Text)).Take(2).ToArray();
        if (headers.Length != 1 || cells.Any(cell => Matches(NonPurchase, cell.Text))) return null;
        var header = headers[0];
        var total = cells.Where(cell => cell.Y > header.Y && Matches(GrandTotal, cell.Text))
            .OrderBy(cell => cell.Y).FirstOrDefault();
        if (total is null) return null;

        var body = cells.Where(cell => cell.Y > header.Y + height * 0.3 && cell.Y < total.Y - height * 0.55).ToArray();
        var priceLabels = body.Where(cell => Matches(OriginalPrice(), cell.Text)).ToArray();
        var equations = body.Where(cell => ReadFormula(cell.Text) is not null).ToArray();
        // Повторяющаяся цена без скидки и отдельная формула отличают этот формат
        // от табличного чека и ресторанного счёта с произвольными переносами.
        if (priceLabels.Length < 2 || equations.Length < 2) return null;
        var left = priceLabels.Select(cell => cell.Left).Order().ElementAt(priceLabels.Length / 2);
        var amountRight = body.Where(cell => AmountField().IsMatch(cell.Text) && equations.Any(equation =>
                Math.Abs(cell.Y - equation.Y) <= height && cell.Left >= equation.Right))
            .Select(cell => cell.Right).DefaultIfEmpty(0).Max();
        var right = Math.Max(amountRight + height,
            equations.Select(cell => cell.Right).Order().ElementAt(equations.Length / 2) + height * 8);
        var area = body.Where(cell => cell.Left >= left - height * 0.75 && cell.Right <= right).ToArray();

        var items = new List<RecognizedReceiptItem>();
        var name = "";
        var uncertainName = false;
        Cell? separateAmount = null;
        foreach (var row in ReceiptOcrParser.GroupRows(area, height))
        {
            var formulaCell = row.Cells.FirstOrDefault(cell => ReadFormula(cell.Text) is not null);
            var labelCells = row.Cells.Where(cell => cell != formulaCell && !AmountField().IsMatch(cell.Text) &&
                (cell.Confidence >= 0.45 || cell.Text.Any(char.IsLetterOrDigit))).ToArray();
            var text = string.Join(' ', labelCells.Select(cell => cell.Text));
            if (IsMetadata(text))
            {
                name = "";
                uncertainName = false;
                separateAmount = null;
                if (Matches(OriginalPrice(), text))
                    labelCells = labelCells.Skip(1).SkipWhile(cell => ReadMoney(cell.Text).HasValue).ToArray();
                else labelCells = [];
                text = string.Join(' ', labelCells.Select(cell => cell.Text));
            }
            if (labelCells.Length > 0 && text.Any(char.IsLetter) &&
                (name.Length > 0 || labelCells[0].Left <= left + height * 2))
            {
                name = name.Length == 0 ? text : JoinName(name, text);
                uncertainName |= labelCells.Any(cell => cell.Confidence < 0.8);
            }

            var amountCell = row.Cells.LastOrDefault(cell => cell != formulaCell && AmountField().IsMatch(cell.Text));
            if (amountCell is not null) separateAmount = amountCell;
            if (formulaCell is null || ReadFormula(formulaCell.Text) is not { } formula) continue;
            var printed = separateAmount is not null && Math.Abs(separateAmount.Y - formulaCell.Y) <= height &&
                separateAmount.Left >= formulaCell.X ? ReadMoney(AmountField().Match(separateAmount.Text).Groups["amount"].Value) : null;
            // Убираем число перед названием, если его подтвердило количество из формулы.
            var prefix = QuantityPrefix().Match(name);
            if (prefix.Success && ReadQuantity(prefix.Groups["count"].Value).Value == formula.Quantity)
                name = name[prefix.Length..];
            var warning = name.Length == 0 ? "Название не прочитано. Уточните его по фото." :
                uncertainName ? "Проверьте название по фото." : null;
            items.Add(ReceiptOcrFields.Finalize(new(name.Length > 0 ? ProductName(name) : "Позиция без названия",
                formula.Quantity, UnitAmount: formula.Price, Amount: formula.Amount ?? printed, Warning: warning)));
            name = "";
            uncertainName = false;
            separateAmount = null;
        }
        if (items.Count < 2) return null;

        var printedTotal = ReceiptOcrSummary.Read(total.Text).FirstOrDefault()?.Amount ??
            cells.Where(cell => cell.Left > total.X && Math.Abs(cell.Y - total.Y) <= height * 0.6)
                .OrderByDescending(cell => cell.Left).Select(cell => ReadMoney(cell.Text)).FirstOrDefault(value => value.HasValue);
        return ReceiptOcrTotals.Check([.. items], printedTotal, qrTotal, true, [], []);
    }

    private static (long Price, decimal Quantity, long? Amount)? ReadFormula(string text)
    {
        var match = Multiplication.Match(text);
        if (!match.Success || match.Groups["leftUnit"].Success || match.Groups["rightUnit"].Success)
            return null;
        var price = match.Groups["left"].Value;
        // Кассовая строка печатает цену с дробной частью перед множителем.
        if (price.Length < 4 || price[^3] is not ('.' or ',') ||
            ReadMoney(price) is not long value || value < 0 ||
            ReadQuantity(match.Groups["right"].Value).Value is not decimal quantity)
            return null;
        return (value, quantity, ReadMoney(match.Groups["amount"].Value));
    }

    private static bool IsMetadata(string text) => Matches(OriginalPrice(), text) || Matches(Discount, text) ||
        Matches(Vat, text) || Matches(FiscalId, text) || Matches(Seller, text) ||
        Matches(FiscalItemMetadata(), text);

    [GeneratedRegex(@"^цена\s+(?:без|до)\s+скидки\s*:", RegexOptions.IgnoreCase)]
    private static partial Regex OriginalPrice();
    [GeneratedRegex(@"^(?:(?:ндс|нас)[\s_]*\d|сер\.\s*№|поверенный\b|[о0]{2,3}\s+[""«]|т[ллеф.]+\s*пост\.|инн\s+постав|\+?\d[\d ()-]{8,}$)", RegexOptions.IgnoreCase)]
    private static partial Regex FiscalItemMetadata();
    [GeneratedRegex(@"^(?<count>[0-9]{1,3})\s*(?=\p{L})")]
    private static partial Regex QuantityPrefix();
    [GeneratedRegex(@"^[HН]?\s*=\s*(?<amount>[\d .,]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex AmountField();
}
