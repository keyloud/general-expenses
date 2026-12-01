using System.Globalization;
using System.IO.Compression;
using Microsoft.AspNetCore.WebUtilities;
using ZXing;

namespace GeneralExpenses.Api;

internal sealed record FiscalQr(long Amount, bool IsPurchase);
internal sealed record OcrQrImage(int Width, int Height, byte[] CompressedGray);

internal static class ReceiptFiscalQr
{
    public static FiscalQr? Read(OcrQrImage? image)
    {
        if (image is not { Width: >= 21 and <= 1600, Height: >= 21 and <= 1600, CompressedGray.Length: > 0 and <= 2_600_000 })
            return null;
        var pixels = new byte[image.Width * image.Height];
        try
        {
            using var source = new MemoryStream(image.CompressedGray);
            using var decompressor = new ZLibStream(source, CompressionMode.Decompress);
            decompressor.ReadExactly(pixels);
            if (decompressor.ReadByte() != -1) return null;
        }
        catch (IOException) { return null; }

        var reader = new BarcodeReaderGeneric { AutoRotate = true };
        reader.Options.TryHarder = true;
        reader.Options.PossibleFormats = [BarcodeFormat.QR_CODE];
        var results = reader.DecodeMultiple(pixels, image.Width, image.Height, RGBLuminanceSource.BitmapFormat.Gray8) ?? [];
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
            !RussianReceiptPatterns.TryReadMoney(sum.ToString(), out var amount) || amount < 0)
            return null;
        return new(amount, sign.ToString() == "1");

        bool DigitField(string name, int min, int max) => fields.TryGetValue(name, out var value) &&
            value.ToString() is var text && text.Length >= min && text.Length <= max && text.All(char.IsAsciiDigit);
    }
}
