using System.Globalization;
using ImageMagick;
using Microsoft.AspNetCore.WebUtilities;
using ZXing;

namespace GeneralExpenses.Api;

internal sealed record FiscalQr(long Amount, bool IsPurchase);

internal static class ReceiptFiscalQr
{
    public static FiscalQr? Read(MagickImage image)
    {
        image.Resize(new MagickGeometry(1600, 1600) { Greater = true });
        if (image.Width < 21 || image.Height < 21) return null;
        using var pixels = image.GetPixels();
        var gray = pixels.ToByteArray("I");
        if (gray is null) return null;
        var reader = new BarcodeReaderGeneric { AutoRotate = true };
        reader.Options.TryHarder = true;
        reader.Options.PossibleFormats = [BarcodeFormat.QR_CODE];
        var results = reader.DecodeMultiple(gray, (int)image.Width, (int)image.Height, RGBLuminanceSource.BitmapFormat.Gray8) ?? [];
        var receipts = results.Select(result => result.Text).Distinct(StringComparer.Ordinal)
            .Select(Parse).OfType<FiscalQr>().ToArray();
        if (receipts.Length > 1)
            throw new ReceiptException(422, "На снимке несколько фискальных QR-кодов. Загрузите чек отдельно.");
        return receipts.SingleOrDefault();
    }

    private static FiscalQr? Parse(string payload)
    {
        // Фискальный QR содержит параметры расчёта. Ссылки и QR чаевых игнорируем.
        if (payload.Length > 256 || payload.Contains("://", StringComparison.Ordinal)) return null;
        var fields = QueryHelpers.ParseQuery(payload);
        if (fields.Count != 6 || fields.Any(field => field.Value.Count != 1)) return null;
        if (!fields.TryGetValue("t", out var date) ||
            !DateTime.TryParseExact(date.ToString(), ["yyyyMMdd'T'HHmm", "yyyyMMdd'T'HHmmss"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
            !DigitField("fn", 16, 16) || !DigitField("i", 1, 10) || !DigitField("fp", 1, 10) ||
            !fields.TryGetValue("n", out var sign) || sign.ToString() is not ("1" or "2" or "3" or "4") ||
            !fields.TryGetValue("s", out var sum) ||
            !decimal.TryParse(sum.ToString(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var rubles) ||
            rubles is < 0 or > 250_000_000m || decimal.Round(rubles, 2) != rubles)
            return null;
        return new((long)(rubles * 100), sign.ToString() == "1");

        bool DigitField(string name, int min, int max) => fields.TryGetValue(name, out var value) &&
            value.ToString() is var text && text.Length >= min && text.Length <= max && text.All(char.IsAsciiDigit);
    }
}
