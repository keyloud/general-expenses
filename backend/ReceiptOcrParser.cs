using static GeneralExpenses.Api.ReceiptOcrText;
using static GeneralExpenses.Api.RussianReceiptPatterns;

namespace GeneralExpenses.Api;

internal static class ReceiptOcrParser
{
    internal sealed record Cell(string Text, double Confidence, double Left, double Right, double Y, double Height, double Slope)
    {
        public double X => (Left + Right) / 2;
    }

    internal sealed record Columns(Cell? Quantity, Cell? Price, Cell? Amount, Cell? Name)
    {
        public double Left => new[] { Quantity, Price, Amount }.Min(cell => cell?.Left ?? double.MaxValue);
    }

    internal sealed record Row(double Y, List<Cell> Cells)
    {
        public string Text => string.Join(' ', Cells.Select(cell => cell.Text));
    }

    public static RecognizedReceiptPhoto Parse(IEnumerable<OcrTextLine?> lines, FiscalQr? fiscalQr = null)
    {
        var cells = lines.Where(line => line is not null && line.Text is { Length: <= 1024 } &&
                !string.IsNullOrWhiteSpace(line.Text) && line.Points is { Length: 4 } &&
                line.Points.All(point => point is [>= 0 and <= 16_000, >= 0 and <= 16_000]))
            .Select(line => ToCell(line!)).Where(cell => cell.Height > 0 && cell.Right > cell.Left).ToArray();
        var items = new List<ReceiptOcrFields.Item>();
        var adjustments = new List<ReceiptOcrAdjustment>();
        var warnings = new List<string>();
        Columns? columns = null;
        ReceiptOcrRetail.Layout? retail = null;
        long? printedTotal = null;
        long? subtotal = null;
        ReceiptOcrSummary.Field? rounding = null;
        var evidence = false;
        var inFooter = false;
        var pastFiscalTotals = false;
        var hasRetailTable = false;
        var waitingForTotal = false;
        var hadSellerBreakdown = false;
        var hadEarlierSection = false;
        var explicitOverall = false;
        double? lastItemY = null;
        double? pendingRetailY = null;

        if (fiscalQr is { IsPurchase: false }) throw NonPurchaseError();
        if (cells.Length == 0)
            return ReceiptOcrTotals.Check([], null, fiscalQr?.Amount, false, [], []);

        var height = Median(cells.Select(cell => cell.Height));
        if (ReceiptOcrFiscalItems.Read(cells, height, fiscalQr?.Amount) is { } fiscalItems)
            return fiscalItems;
        var rows = GroupRows(cells, height);
        var kinds = rows.Select(row => Classify(row.Text, row.Cells[0].Text)).ToArray();
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            var text = row.Text;
            var kind = kinds[index];
            if (kind == ReceiptRowKind.NonPurchase) throw NonPurchaseError();

            var adjacent = index > 0 && row.Y - rows[index - 1].Y <= height * 1.5
                ? row.Cells.Concat(rows[index - 1].Cells).ToArray() : row.Cells.ToArray();
            var retailTable = pastFiscalTotals ? null : ReceiptOcrRetail.FindLayout(row.Cells, adjacent, height);
            if (retailTable is not null)
            {
                OpenSection();
                retail = retailTable;
                hasRetailTable = true;
                evidence = true;
                pendingRetailY = null;
                continue;
            }

            if (waitingForTotal && kind == ReceiptRowKind.Text && ReadMoney(text) is >= 0 and var nextTotal)
            {
                printedTotal = nextTotal;
                waitingForTotal = false;
                continue;
            }
            waitingForTotal = false;

            if (inFooter && (kind == ReceiptRowKind.FiscalId || Matches(EndOfFiscalSummary, text)))
                pastFiscalTotals = true;
            if (pastFiscalTotals && retail is not null) continue;
            var fields = kind is ReceiptRowKind.Summary or ReceiptRowKind.SellerSubtotal
                ? [] : ReceiptOcrSummary.Read(text);
            if (fields.Any(field => field.Kind != ReceiptOcrSummary.Kind.Metadata))
            {
                if (pastFiscalTotals) continue;
                foreach (var field in fields)
                {
                    if (field.Kind == ReceiptOcrSummary.Kind.Adjustment)
                    {
                        var signed = field.Amount is long value
                            ? Math.Abs(value) * (Matches(Surcharge, field.Label) ? 1 : -1) : (long?)null;
                        adjustments.Add(new(field.Label, signed, Matches(ItemAdjustment, field.Label)));
                    }
                    else if (field.Kind == ReceiptOcrSummary.Kind.Total)
                    {
                        if (field.Amount is >= 0) printedTotal = field.Amount;
                        waitingForTotal = !field.HasValue;
                        explicitOverall = Matches(AmountDue, field.Label);
                        inFooter = true;
                    }
                    else if (field.Kind == ReceiptOcrSummary.Kind.Subtotal)
                    {
                        if (field.Amount is >= 0) subtotal = field.Amount;
                        inFooter |= retail is not null;
                    }
                    else if (field.Kind == ReceiptOcrSummary.Kind.Rounding)
                    {
                        rounding = field;
                        inFooter |= retail is not null;
                    }
                }
                lastItemY = null;
                pendingRetailY = null;
                continue;
            }
            if (kind is ReceiptRowKind.Summary or ReceiptRowKind.SellerSubtotal)
            {
                hadSellerBreakdown = true;
                if (kind == ReceiptRowKind.Summary) inFooter = true;
            }

            var table = kind == ReceiptRowKind.Text && !pastFiscalTotals ? ReceiptOcrFields.FindColumns(row.Cells) : null;
            if (table is not null || kind is ReceiptRowKind.Header or ReceiptRowKind.Seller)
            {
                // Новый заголовок после итога может открывать расчёт другого продавца.
                if (inFooter && (table is not null || kind == ReceiptRowKind.Seller))
                {
                    OpenSection();
                }
                columns = table ?? columns;
                evidence |= table is { Quantity: not null, Amount: not null } || kind == ReceiptRowKind.Header;
            }
            if (kind != ReceiptRowKind.Text || inFooter || table is not null || fields.Length > 0)
            {
                evidence |= kind == ReceiptRowKind.FiscalId;
                lastItemY = null;
                pendingRetailY = null;
                continue;
            }

            if (retail is not null)
            {
                var hasSku = RetailSku.IsMatch(text);
                if (ReceiptOcrRetail.ReadDetails(row.Cells, retail, height) is { } values)
                {
                    if (values.Name.Any(char.IsLetter))
                        items.Add(values);
                    else if (pendingRetailY.HasValue && row.Y - pendingRetailY.Value <= height * 2.5)
                        items[^1] = ReceiptOcrRetail.WithLabel(values, items[^1].Name, items[^1].Sku);
                    else
                        warnings.Add("Найдена строка с ценой без названия товара. Сверьте позиции с фото.");
                    pendingRetailY = null;
                }
                else if (hasSku || (text.Count(char.IsLetter) > 1 && index + 1 < rows.Count &&
                    row.Y + height * 2.5 >= rows[index + 1].Y && kinds[index + 1] == ReceiptRowKind.Text &&
                    ReceiptOcrRetail.ReadDetails(rows[index + 1].Cells, retail, height) is not null))
                {
                    var (name, sku) = ReceiptOcrRetail.ProductLabel(text);
                    if (name.Any(char.IsLetter))
                    {
                        items.Add(new(name, Sku: sku));
                        pendingRetailY = row.Y;
                    }
                }
                else if (pendingRetailY.HasValue && text.Count(char.IsLetter) > 1 &&
                    row.Y - pendingRetailY.Value <= height * 1.5)
                {
                    items[^1] = items[^1] with { Name = JoinName(items[^1].Name, text) };
                    pendingRetailY = row.Y;
                }
                continue;
            }

            if (ReceiptOcrFields.ReadDetails(text, lastItemY.HasValue ? items[^1] : null) is { } details)
            {
                items[^1] = details;
                lastItemY = row.Y;
                continue;
            }
            if (ReceiptOcrFields.ReadItem(row.Cells, columns, height) is { } item)
            {
                items.Add(item);
                lastItemY = row.Y;
                continue;
            }

            if (!text.Any(char.IsLetter) || RussianReceiptPatterns.Marking.IsMatch(text)) continue;
            if (index + 1 < rows.Count && kinds[index + 1] == ReceiptRowKind.Text &&
                ReceiptOcrFields.IsDetail(rows[index + 1].Text))
            {
                var name = ProductName(text);
                if (name.Length > 0) items.Add(new(name));
                lastItemY = row.Y;
            }
            else if (lastItemY.HasValue && row.Y - lastItemY.Value <= height * 1.75 &&
                row.Cells[^1].Right - row.Cells[0].Left > height * 0.6 &&
                (columns is null || row.Cells[^1].Right < columns.Left + height &&
                    (columns.Name is null || row.Cells[0].X >= columns.Name.Left - height * 2)))
            {
                // Перенос названия лежит в левой колонке и не содержит ценовой части.
                var previous = items[^1];
                items[^1] = previous with { Name = JoinName(previous.Name, text) };
                lastItemY = row.Y;
            }
            else lastItemY = null;
        }

        if (hadEarlierSection && (!explicitOverall || !hadSellerBreakdown)) printedTotal = null;
        if (printedTotal is null && (hadSellerBreakdown || hadEarlierSection))
            warnings.Add("Найдены итоги продавцов. Сверьте общий итог с оригиналом.");
        // Артикул помогает обнаружить разночтения OCR, но каждая покупка остаётся отдельной строкой.
        var conflictingSkus = items.Where(item => item.Sku is not null).GroupBy(item => item.Sku!)
            .Where(group => group.Select(item => item.Name).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any())
            .Select(group => group.Key).ToHashSet();
        var recognized = items.Select(item =>
        {
            var result = ReceiptOcrFields.Finalize(item);
            if (item.Sku is not null && conflictingSkus.Contains(item.Sku))
            {
                const string nameWarning = "У одинакового артикула распознаны разные названия. Сверьте название по фото.";
                result = result with { Warning = result.Warning is null ? nameWarning : result.Warning + " " + nameWarning };
            }
            return result;
        }).ToArray();
        return ReceiptOcrTotals.Check(recognized, printedTotal,
            fiscalQr?.Amount, evidence || printedTotal.HasValue || hadSellerBreakdown, [.. adjustments], [.. warnings],
            subtotal, rounding, hasRetailTable);

        void OpenSection()
        {
            if (!inFooter) return;
            hadEarlierSection |= printedTotal.HasValue;
            printedTotal = null;
            subtotal = null;
            rounding = null;
            explicitOverall = false;
            inFooter = false;
            pastFiscalTotals = false;
            columns = null;
            retail = null;
        }
    }

    private static ReceiptException NonPurchaseError() =>
        new(422, "На фото возврат, расход или чек коррекции. Для импорта нужен чек покупки.");

    private static Cell ToCell(OcrTextLine line)
    {
        var points = line.Points;
        return new(Normalize(line.Text), line.Confidence, points.Min(point => point[0]), points.Max(point => point[0]),
            points.Average(point => point[1]),
            (Math.Abs(points[3][1] - points[0][1]) + Math.Abs(points[2][1] - points[1][1])) / 2.0,
            (points[1][1] - points[0][1]) / (double)Math.Max(1, points[1][0] - points[0][0]));
    }

    internal static List<Row> GroupRows(Cell[] cells, double height)
    {
        // Наклон на фото меняется по высоте. Сравниваем центры ячеек после
        // поправки по наклону соседних длинных блоков обычной высоты.
        // Привязка к середине их левых краёв уменьшает влияние текста на фоне.
        var guides = cells.Where(cell => cell.Right - cell.Left > height * 2 && cell.Text.Any(char.IsLetter) &&
            cell.Height <= height * 1.6 && Math.Abs(cell.Slope) <= 0.2).ToArray();
        var left = guides.Length == 0 ? cells.Min(cell => cell.Left) : Median(guides.Select(cell => cell.Left));
        var positioned = cells.Select(cell => (Cell: cell, Y: cell.Y - (cell.X - left) *
            Median(guides.OrderBy(guide => Math.Abs(cell.Y - guide.Y)).Take(3).Select(guide => guide.Slope).DefaultIfEmpty(0))));
        var rows = new List<Row>();
        foreach (var (cell, y) in positioned.OrderBy(entry => entry.Y))
        {
            // У соседних блоков наклон может быть оценён по разным строкам.
            // Близкие исходные центры подтверждают строку, если колонки не пересекаются.
            if (rows.Count > 0 && (y - rows[^1].Y <= height * 0.48 ||
                y - rows[^1].Y <= height * 0.75 && rows[^1].Cells.All(other =>
                    Math.Abs(other.Y - cell.Y) <= height * 0.4 &&
                    (other.Right < cell.Left || cell.Right < other.Left))))
                rows[^1].Cells.Add(cell);
            else rows.Add(new(y, [cell]));
        }
        foreach (var row in rows) row.Cells.Sort((a, b) => a.Left.CompareTo(b.Left));
        return rows;
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted[sorted.Length / 2];
    }
}
