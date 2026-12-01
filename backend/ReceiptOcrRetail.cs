using static GeneralExpenses.Api.ReceiptOcrText;
using static GeneralExpenses.Api.RussianReceiptPatterns;
using Cell = GeneralExpenses.Api.ReceiptOcrParser.Cell;
using Item = GeneralExpenses.Api.ReceiptOcrFields.Item;

namespace GeneralExpenses.Api;

internal static class ReceiptOcrRetail
{
    internal enum Field { Name, Price, Discount, NetPrice, Quantity, Amount, Vat }
    internal sealed record Column(Field Field, Cell Header);
    internal sealed record Layout(Column[] Columns, bool PercentageDiscount);

    public static Layout? FindLayout(List<Cell> row, IReadOnlyList<Cell> adjacent, double height)
    {
        var columns = new List<Column>();
        Add(Field.Name, ColumnName, adjacent);
        Add(Field.Price, ColumnPrice, adjacent);
        Add(Field.Discount, RetailDiscount, adjacent);
        Add(Field.Quantity, ColumnQuantity, adjacent);
        Add(Field.Amount, RetailAmount, row);
        Add(Field.Vat, RetailVat, adjacent);
        Add(Field.NetPrice, RetailNetPrice, adjacent);
        // Заголовок «Цена со скидкой» иногда разбит на две строки.
        if (columns.All(column => column.Field != Field.NetPrice))
        {
            var prefix = adjacent.FirstOrDefault(cell => Matches(RetailPricePrefix, cell.Text) &&
                row.Any(tail => Label(tail.Text) == "скидкой" && Math.Abs(tail.X - cell.X) <= height));
            if (prefix is not null) columns.Add(new(Field.NetPrice, prefix));
        }
        var fields = columns.Select(column => column.Field).ToHashSet();
        var hasRetailHeader = fields.Contains(Field.Discount) || fields.Contains(Field.NetPrice) ||
            fields.Contains(Field.Vat) || (!fields.Contains(Field.Name) &&
                columns.Any(column => column.Field == Field.Amount && Matches(GrandTotal, column.Header.Text)));
        if (!fields.Contains(Field.Quantity) || !fields.Contains(Field.Amount) ||
            (!fields.Contains(Field.NetPrice) && !fields.Contains(Field.Price)) ||
            !hasRetailHeader)
            return null;

        return new(columns.OrderBy(column => column.Header.X).ToArray(),
            columns.Any(column => column.Field == Field.Discount && column.Header.Text.Contains('%')));

        void Add(Field field, System.Text.RegularExpressions.Regex pattern, IReadOnlyList<Cell> cells)
        {
            var header = cells.FirstOrDefault(cell => Matches(pattern, cell.Text));
            if (header is not null) columns.Add(new(field, header));
        }
    }

    public static (string Name, string? Sku) ProductLabel(string text)
    {
        var sku = RetailSku.Match(text);
        return sku.Success ? (ProductName(sku.Groups["name"].Value), sku.Groups["code"].Value) : (ProductName(text), null);
    }

    public static Item? ReadDetails(List<Cell> row, Layout layout, double height)
    {
        var numericColumns = layout.Columns.Where(column => column.Field != Field.Name).ToArray();
        var values = new Dictionary<Field, Cell>();
        var tokens = row.Count == 1 ? row[0].Text.Split(' ') : [];
        var tail = tokens.TakeLast(numericColumns.Length).ToArray();
        (string Name, string? Sku) label;
        if (tail.Length == numericColumns.Length && numericColumns
            .Select((column, index) => Accepts(column.Field, tail[index])).All(valid => valid))
        {
            // Когда OCR склеил всю числовую строку, порядок даёт распознанный заголовок.
            for (var index = 0; index < tail.Length; index++)
                values[numericColumns[index].Field] = row[0] with { Text = tail[index] };
            label = ProductLabel(string.Join(' ', tokens.Take(tokens.Length - tail.Length)));
        }
        else
        {
            foreach (var cell in row)
            {
                var column = layout.Columns.MinBy(column => Math.Abs(column.Header.X - cell.X))!;
                if (Math.Abs(column.Header.X - cell.X) > height * 2.5 ||
                    column.Field is Field.Name or Field.Vat)
                    continue;
                if (Accepts(column.Field, cell.Text) && (!values.TryGetValue(column.Field, out var old) ||
                    Math.Abs(cell.X - column.Header.X) < Math.Abs(old.X - column.Header.X)))
                    values[column.Field] = cell;
            }
            var nameColumn = layout.Columns.FirstOrDefault(column => column.Field == Field.Name);
            var firstValue = values.Values.Select(cell => cell.Left).DefaultIfEmpty(0).Min();
            var productText = string.Join(' ', row.Where(cell => cell.Left < firstValue &&
                (nameColumn is null || cell.Left <= nameColumn.Header.Right)).Select(cell => cell.Text));
            label = nameColumn is not null || RetailSku.IsMatch(productText) ? ProductLabel(productText) : ("", null);
        }

        var (quantity, unit) = ReadCount(values.GetValueOrDefault(Field.Quantity)?.Text ?? "");
        var original = MoneyAt(Field.Price);
        var net = MoneyAt(Field.NetPrice);
        var amount = MoneyAt(Field.Amount);
        var printedDiscount = values.TryGetValue(Field.Discount, out var printed) && ReadMoney(printed.Text) is long reduction
            ? Math.Abs(reduction) : (long?)null;
        var hasPercent = values.TryGetValue(Field.Discount, out var discountCell) &&
            discountCell.Text.Contains('%');
        if (amount is null && (quantity is null || (net is null && original is null))) return null;

        // Если напечатана цена со скидкой, именно она относится к итоговой стоимости.
        // При пропуске этой колонки исходную цену нельзя подставлять вместо неё.
        var hasNetColumn = numericColumns.Any(column => column.Field == Field.NetPrice);
        var unitAmount = net ?? (hasNetColumn || hasPercent || printedDiscount is not (null or 0) ? null : original);
        var gross = ReceiptOcrTotals.Product(quantity, original);
        var lineAmount = amount ?? ReceiptOcrTotals.Product(quantity, unitAmount);
        var discount = gross.HasValue && lineAmount.HasValue && gross >= lineAmount &&
            (printedDiscount is >= 0 || hasPercent || net.HasValue) ? gross - lineAmount : null;
        var warning = values.Values.Any(cell => cell.Confidence < 0.8) || (hasNetColumn && net is null) ||
            (amount is null && lineAmount is null) ? "Сверьте количество, цену и сумму позиции по фото." : null;
        if (printedDiscount is not null && discount is long lineDiscount && !layout.PercentageDiscount &&
            Math.Abs(printedDiscount.Value - lineDiscount) > 1 &&
            !(original.HasValue && net.HasValue && Math.Abs(original.Value - net.Value - printedDiscount.Value) <= 1))
            warning = "Сверьте скидку по позиции с фото.";

        return WithLabel(new(label.Name, quantity, unit, unitAmount, amount, warning, original, discount), label.Name, label.Sku);

        long? MoneyAt(Field field) => values.TryGetValue(field, out var cell) && ReadMoney(cell.Text) is >= 0 and var value
            ? value : null;
    }

    public static Item WithLabel(Item item, string name, string? sku)
    {
        var unit = item.Unit;
        if (unit is null && item.Quantity is decimal count && count != decimal.Truncate(count) &&
            RetailWeight.Match(Label(name)) is { Success: true } weight)
            unit = weight.Groups["unit"].Value;
        return item with { Name = name, Unit = unit, Sku = sku };
    }

    private static (decimal? Value, string? Unit) ReadCount(string text) =>
        ReadQuantity(text.TrimStart('*', '×', 'x', 'х', 'X', 'Х').TrimStart());

    private static bool Accepts(Field field, string text) => field switch
    {
        Field.Quantity => ReadCount(text).Value.HasValue,
        Field.Vat => text.Length == 1 && char.IsLetter(text[0]) || ReadMoney(text.TrimEnd('%')) is >= 0 and <= 10000,
        Field.Discount when text.EndsWith('%') => ReadMoney(text.TrimEnd('%')) is >= 0 and <= 10000,
        Field.Discount => ReadMoney(text).HasValue,
        _ => ReadMoney(text) is >= 0,
    };
}
