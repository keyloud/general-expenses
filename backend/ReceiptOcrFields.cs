using static GeneralExpenses.Api.ReceiptOcrText;
using static GeneralExpenses.Api.RussianReceiptPatterns;
using System.Text.RegularExpressions;
using Cell = GeneralExpenses.Api.ReceiptOcrParser.Cell;

namespace GeneralExpenses.Api;

internal static partial class ReceiptOcrFields
{
    internal sealed record Item(string Name, decimal? Quantity = null, string? Unit = null,
        long? UnitAmount = null, long? Amount = null, string? Warning = null,
        long? OriginalUnitAmount = null, long? Discount = null, string? Sku = null);

    public static ReceiptOcrParser.Columns? FindColumns(List<Cell> cells)
    {
        var headers = cells.SelectMany(cell => ExpandCell(cell, IsColumnLabel)).ToArray();
        var quantity = headers.FirstOrDefault(cell => Matches(ColumnQuantity, cell.Text));
        var price = headers.FirstOrDefault(cell => Matches(ColumnPrice, cell.Text));
        var amount = headers.FirstOrDefault(cell => Matches(ColumnAmount, cell.Text));
        var name = headers.FirstOrDefault(cell => Matches(ColumnName, cell.Text));
        return (quantity is not null || price is not null || amount is not null) &&
            (name is not null || (quantity is not null && (price is not null || amount is not null)))
            ? new(quantity, price, amount, name) : null;
    }

    private static bool IsColumnLabel(string text) => Matches(ColumnName, text) || Matches(ColumnQuantity, text) ||
        Matches(ColumnPrice, text) || Matches(ColumnAmount, text);

    public static bool IsDetail(string text) => QuantityField.IsMatch(text) || UnitField.IsMatch(text) || PriceField.IsMatch(text) ||
        AmountField.IsMatch(text) || Multiplication.IsMatch(text);

    public static Item? ReadDetails(string text, Item? previous)
    {
        if (previous is null) return null;
        var quantityField = QuantityField.Match(text);
        if (quantityField.Success)
        {
            var (quantity, unit) = ReadQuantity(quantityField.Groups["value"].Value);
            return previous with { Quantity = quantity ?? previous.Quantity, Unit = unit ?? previous.Unit,
                Warning = quantity.HasValue ? previous.Warning : "Проверьте количество по фото." };
        }
        var unitField = UnitField.Match(text);
        if (unitField.Success)
            return previous with { Unit = unitField.Groups["value"].Value.ToLowerInvariant().TrimEnd('.') };
        var priceField = PriceField.Match(text);
        if (priceField.Success)
            return previous with { UnitAmount = ReadMoney(priceField.Groups["value"].Value) ?? previous.UnitAmount };
        var amountField = AmountField.Match(text);
        if (amountField.Success)
            return previous with { Amount = ReadMoney(amountField.Groups["value"].Value) ?? previous.Amount };
        return ReadEquation(text, previous);
    }

    private static Item? ReadEquation(string text, Item item)
    {
        var formula = Multiplication.Match(text);
        if (!formula.Success) return null;
        var left = formula.Groups["left"].Value;
        var right = formula.Groups["right"].Value;
        var (leftQuantity, leftUnit) = ReadQuantity(left + formula.Groups["leftUnit"].Value);
        var (rightQuantity, rightUnit) = ReadQuantity(right + formula.Groups["rightUnit"].Value);
        // Цена допускает только две дробные цифры, количество — до шести.
        // Единица измерения или уже напечатанное поле могут снять неоднозначность.
        var printed = ReadMoney(formula.Groups["amount"].Value);
        var order = new[]
        {
            (Quantity: leftQuantity, Unit: leftUnit, Price: rightUnit is null ? ReadMoney(right) : null),
            (Quantity: rightQuantity, Unit: rightUnit, Price: leftUnit is null ? ReadMoney(left) : null),
        }.Where(part => part.Quantity.HasValue && part.Price.HasValue).ToArray();
        var known = order.Where(part => (!item.Quantity.HasValue || part.Quantity == item.Quantity) &&
            (!item.UnitAmount.HasValue || part.Price == item.UnitAmount)).Distinct().ToArray();
        if (known.Length == 1)
            return item with { Quantity = known[0].Quantity, Unit = known[0].Unit ?? item.Unit,
                UnitAmount = known[0].Price, Amount = printed ?? item.Amount };

        var products = order.Select(part => ReceiptOcrTotals.Product(part.Quantity, part.Price)).Distinct().ToArray();
        var derived = products.Length == 1 ? products[0] : null;
        return item with { Amount = printed ?? item.Amount ?? derived,
            Warning = "Сверьте количество и цену за единицу по фото." };
    }

    public static Item? ReadItem(List<Cell> row, ReceiptOcrParser.Columns? columns, double height)
    {
        if (columns is not null)
        {
            var tableItem = ReadTableRow(row, columns, height);
            if (tableItem is not null || row.Count > 1) return tableItem;
        }
        if (row.Count == 1)
        {
            var text = row[0].Text;
            var formula = InlineEquation.Match(text);
            if (formula.Success)
                return ReadEquation(formula.Groups["equation"].Value,
                    new(ProductName(formula.Groups["name"].Value)));
            var joined = InlineColumns.Match(text);
            if (joined.Success)
                return ReadColumnsWithoutHeader(ProductName(joined.Groups["name"].Value),
                    joined.Groups["quantity"].Value, joined.Groups["price"].Value, ReadMoney(joined.Groups["amount"].Value));
            var inline = InlineAmount.Match(text);
            if (!inline.Success) return null;
            return new(ProductName(inline.Groups["name"].Value), Amount: ReadMoney(inline.Groups["amount"].Value),
                Warning: "Проверьте цену и количество по фото.");
        }

        var last = row[^1];
        var endAmount = ReadMoney(last.Text);
        if (endAmount is null) return null;
        var nameEnd = row.Count - 1;
        while (nameEnd > 0 && ReadQuantity(row[nameEnd - 1].Text).Value.HasValue) nameEnd--;
        var name = ProductName(string.Join(' ', row.Take(nameEnd).Select(cell => cell.Text)));
        if (!name.Any(char.IsLetter)) return null;
        if (row.Count - nameEnd == 3)
            return ReadColumnsWithoutHeader(name, row[nameEnd].Text, row[nameEnd + 1].Text, endAmount);
        decimal? quantity = null;
        string? unit = null;
        // Без заголовка одно соседнее число может означать цену за единицу.
        if (row.Count - nameEnd == 2 && ReadQuantity(row[^2].Text) is { Value: decimal suffix, Unit: not null and var suffixUnit })
            (quantity, unit) = (suffix, suffixUnit);
        return new(name, quantity, unit, Amount: endAmount,
            Warning: last.Confidence < 0.8 ? "Проверьте сумму позиции по фото." : null);
    }

    private static Item ReadColumnsWithoutHeader(string name, string quantityText, string priceText, long? amount)
    {
        var (quantity, unit) = ReadQuantity(quantityText);
        var price = ReadMoney(priceText);
        if (unit is not null) return new(name, quantity, unit, price, amount);
        // Совпавшее произведение подтверждает сумму, но не порядок двух чисел.
        if (quantity.HasValue && price.HasValue && ReadMoney(quantityText) is null &&
            ReceiptOcrTotals.Product(quantity, price) == amount)
            return new(name, quantity, null, price, amount);
        return new(name, Amount: amount, Warning: "Сверьте количество и цену за единицу по фото.");
    }

    private static Item? ReadTableRow(List<Cell> cells, ReceiptOcrParser.Columns columns, double height)
    {
        var nameCells = cells.Where(cell => cell.X < columns.Left - height * 0.25 &&
            (columns.Name is null || cell.X >= columns.Name.Left - height * 2) &&
            cell.Height <= height * 2).ToArray();
        var names = nameCells.Where(cell => cell.Confidence >= 0.45 || cell.Height >= height * 0.6).ToArray();
        var name = ProductName(string.Join(' ', names.Select(cell => cell.Text)));
        if (!name.Any(char.IsLetter)) return null;
        Cell? quantityCell = null;
        Cell? priceCell = null;
        Cell? amountCell = null;
        var numericColumns = new[] { columns.Quantity, columns.Price, columns.Amount }.OfType<Cell>().ToArray();
        var values = cells.Where(cell => cell.Left >= columns.Left - height * 1.6 && !nameCells.Contains(cell))
            .SelectMany(cell => ExpandCell(cell, IsTableNumber));
        foreach (var cell in values)
        {
            var closest = numericColumns.MinBy(column => Math.Abs(column.X - cell.X))!;
            if (Math.Abs(closest.X - cell.X) > height * 2.25) continue;
            if (closest == columns.Quantity) quantityCell = Closest(quantityCell, cell, closest);
            else if (closest == columns.Price) priceCell = Closest(priceCell, cell, closest);
            else amountCell = Closest(amountCell, cell, closest);
        }
        if (quantityCell is null && priceCell is null && amountCell is null) return null;
        var (quantity, unit) = ReadTableQuantity(quantityCell?.Text ?? "");
        var price = ReadMoney(priceCell?.Text ?? "");
        var amount = ReadMoney(amountCell?.Text ?? "");
        var warning = (amountCell?.Confidence is < 0.8 || priceCell?.Confidence is < 0.8 || quantityCell?.Confidence is < 0.8)
            ? "Сверьте число в позиции с фото."
            : names.Length != nameCells.Length || names.Any(cell => cell.Confidence < 0.7) ? "Проверьте название по фото." : null;
        // Потерянный разделитель восстанавливаем, только когда распознанные цена
        // и количество независимо дают в копейках ровно те же цифры.
        if (amountCell is { Text.Length: >= 3 } && amountCell.Text.All(char.IsAsciiDigit) &&
            priceCell is not null && priceCell.Text.IndexOfAny(['.', ',']) >= 0 &&
            ReceiptOcrTotals.Product(quantity, price) is > 0 and var calculated && amount == calculated * 100)
        {
            amount = calculated;
            warning ??= "Сверьте десятичный разделитель в сумме по фото.";
        }
        return new(name, quantity, unit, price, amount, warning);
    }

    private static bool IsTableNumber(string text) => ReadMoney(text).HasValue || ReadTableQuantity(text).Value.HasValue;

    private static IEnumerable<Cell> ExpandCell(Cell cell, Func<string, bool> canRead)
    {
        if (!cell.Text.Contains(' ') || canRead(cell.Text)) return [cell];
        var parts = CellWords().Matches(cell.Text);
        if (parts.Count < 2 || !parts.All(part => canRead(part.Value))) return [cell];
        // OCR вернул один прямоугольник для нескольких колонок. Положение частей
        // оцениваем по их месту в тексте, затем соотносим с заголовком таблицы.
        var scale = (cell.Right - cell.Left) / cell.Text.Length;
        return parts.Select(part => cell with
        {
            Text = part.Value,
            Left = cell.Left + part.Index * scale,
            Right = cell.Left + (part.Index + part.Length) * scale,
        });
    }

    private static Cell Closest(Cell? old, Cell cell, Cell column) =>
        old is null || Math.Abs(column.X - cell.X) < Math.Abs(column.X - old.X) ? cell : old;

    [GeneratedRegex(@"\S+")]
    private static partial Regex CellWords();

    public static RecognizedReceiptItem Finalize(Item item)
    {
        var warning = item.Warning;
        var calculated = ReceiptOcrTotals.Product(item.Quantity, item.UnitAmount);
        var amount = item.Amount ?? calculated;
        if (amount is null or < 0)
            warning ??= "Уточните сумму позиции по фото.";
        else if (item.Amount.HasValue && calculated.HasValue && item.Amount != calculated)
            warning = "Количество × цена расходится с напечатанной суммой. Проверьте возможную скидку.";
        else if (item.Quantity is null)
            warning ??= "Количество не прочитано. Его можно уточнить по фото.";
        else if (item.Quantity is > 1 and <= 999 && item.Quantity == decimal.Truncate(item.Quantity.Value) &&
            amount.Value % (long)item.Quantity.Value != 0)
            warning ??= "Сумма позиции не делится на целые порции в копейках.";
        return new(item.Name, item.Quantity, item.UnitAmount, warning, item.Unit, amount is >= 0 ? amount : null,
            item.OriginalUnitAmount, item.Discount);
    }
}
