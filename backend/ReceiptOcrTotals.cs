namespace GeneralExpenses.Api;

internal static class ReceiptOcrTotals
{
    public static long? Product(decimal? quantity, long? unitAmount)
    {
        if (quantity is null || unitAmount is null) return null;
        var amount = decimal.Round(quantity.Value * unitAmount.Value, 0, MidpointRounding.AwayFromZero);
        return amount is >= 0 and <= 10_000_000_000L ? (long)amount : null;
    }

    public static RecognizedReceiptPhoto Check(RecognizedReceiptItem[] items, long? printedTotal,
        long? qrTotal, bool evidence, ReceiptOcrAdjustment[] adjustments, string[] warnings,
        long? subtotal = null, ReceiptOcrSummary.Field? rounding = null, bool hasRetailTable = false)
    {
        // При расхождении показываем обе суммы. QR-код служит независимой сверкой,
        // а владелец видит именно тот итог, который распознан в печатной строке.
        if (printedTotal.HasValue && qrTotal.HasValue && printedTotal != qrTotal)
            warnings = [.. warnings, "Итог на фото расходится с суммой из фискального QR-кода."];
        var total = printedTotal ?? qrTotal;
        long? sum = items.Length > 0 && items.All(item => item.Amount.HasValue)
            ? items.Sum(item => item.Amount!.Value) : null;
        var embeddedDiscount = items.Sum(item => item.Discount ?? 0);
        if (embeddedDiscount > 0)
        {
            // Сводная скидка часто повторяет скидки в ценах строк. Печатный размер
            // может отличаться на копейку из-за округления каждой весовой позиции.
            var separatelyPrinted = adjustments.Where(adjustment => !MatchesEmbedded(adjustment) ||
                ReceiptOcrText.Matches(RussianReceiptPatterns.OverallDiscount, adjustment.Label)).ToArray();
            var explicitDiscountFits = separatelyPrinted.All(adjustment => adjustment.Amount.HasValue) &&
                FitsTotal(sum + separatelyPrinted.Sum(adjustment => adjustment.Amount!.Value));
            var totalWithoutDiscount = sum == subtotal && FitsTotal(sum) &&
                adjustments.All(adjustment => adjustment.Amount is <= 0);
            adjustments = adjustments.Select(adjustment => adjustment.Amount is < 0 &&
                (totalWithoutDiscount || MatchesEmbedded(adjustment)) &&
                !(explicitDiscountFits && ReceiptOcrText.Matches(RussianReceiptPatterns.OverallDiscount, adjustment.Label))
                ? adjustment with { IncludedInItems = true } : adjustment).ToArray();
        }

        if (adjustments.Any(adjustment => adjustment.Amount is null))
            warnings = [.. warnings, "Не удалось прочитать сумму одной из скидок или наценок."];
        var applied = adjustments.Where(adjustment => !adjustment.IncludedInItems).ToArray();
        var beforeRounding = applied.All(adjustment => adjustment.Amount.HasValue)
            ? sum + applied.Sum(adjustment => adjustment.Amount!.Value) : null;
        if (hasRetailTable && subtotal.HasValue && sum.HasValue && subtotal != sum && subtotal != beforeRounding &&
            subtotal != sum + embeddedDiscount)
            warnings = [.. warnings, "Подытог на фото расходится с суммой распознанных товаров."];
        if (rounding is not null)
        {
            var signed = ReadRounding(rounding, total, beforeRounding, subtotal);
            var adjustment = new ReceiptOcrAdjustment("Округление", signed, false);
            adjustments = [.. adjustments, adjustment];
            applied = [.. applied, adjustment];
            if (signed is null) warnings = [.. warnings, "Сверьте сумму и знак округления по фото."];
        }

        var difference = sum - total;
        var explained = difference.HasValue && difference != 0 && applied.Length > 0 &&
            applied.All(adjustment => adjustment.Amount.HasValue) && sum + applied.Sum(a => a.Amount!.Value) == total;
        return new(items, total, evidence || qrTotal.HasValue, adjustments,
            new(sum, difference, explained), printedTotal, qrTotal, warnings.Distinct().ToArray(), subtotal, hasRetailTable);

        bool MatchesEmbedded(ReceiptOcrAdjustment adjustment) =>
            adjustment.Amount is < 0 and var reduction && Math.Abs(embeddedDiscount + reduction) <= 1;

        bool FitsTotal(long? amount) => total - amount is long delta && (rounding switch
        {
            null => delta == 0,
            { Amount: long value, HasSign: true } => delta == value,
            { Amount: long value } => Math.Abs(delta) == value,
            _ => false,
        });
    }

    private static long? ReadRounding(ReceiptOcrSummary.Field field, long? total, long? fromItems, long? subtotal)
    {
        if (field.HasSign || field.Amount is null or 0) return field.Amount;
        // Если знак не напечатан, восстанавливаем его только при однозначной сверке.
        var candidates = new[] { total - fromItems, total - subtotal }.OfType<long>()
            .Where(delta => Math.Abs(delta) == field.Amount).Distinct().ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }
}
