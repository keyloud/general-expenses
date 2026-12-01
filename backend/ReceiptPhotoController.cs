using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace GeneralExpenses.Api;

[ApiController]
[Route("api/receipts/{receiptId}/imports")]
public sealed class ReceiptPhotoController(ReceiptStore store, IReceiptRecognizer recognizer) : ControllerBase
{
    private const int MaxPhotoBytes = 4 * 1024 * 1024;

    [HttpPost("recognize")]
    [EnableRateLimiting("receipt-photos")]
    [RequestSizeLimit(MaxPhotoBytes + 8192)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxPhotoBytes)]
    public async Task<ActionResult<RecognizedReceiptPhoto>> Recognize(string receiptId, IFormFile photo, CancellationToken ct)
    {
        try
        {
            await store.EnsureCanImportAsync(receiptId, ct);
            if (photo.Length is < 12 or > MaxPhotoBytes)
                throw new ReceiptException(400, "Выберите фото размером до 4 МБ.");
            await using var stream = photo.OpenReadStream();
            var signature = new byte[12];
            await stream.ReadExactlyAsync(signature, ct);
            var type = PhotoType(signature);
            if (type is null) throw new ReceiptException(415, "Поддерживаются фото JPEG, PNG и HEIC.");
            stream.Position = 0;
            return Ok(await recognizer.RecognizeAsync(stream, type, ct));
        }
        catch (ReceiptException error) { return Problem(statusCode: error.Status, title: error.Message); }
    }

    // Проверяем сигнатуру файла: расширение и MIME-тип присылает клиент.
    private static string? PhotoType(ReadOnlySpan<byte> signature)
    {
        if (signature.StartsWith(new byte[] { 0xff, 0xd8, 0xff })) return "image/jpeg";
        if (signature.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return "image/png";
        if (signature[4..8].SequenceEqual("ftyp"u8) &&
            (signature[8..].SequenceEqual("heic"u8) || signature[8..].SequenceEqual("heix"u8)
            || signature[8..].SequenceEqual("mif1"u8) || signature[8..].SequenceEqual("hevc"u8)))
            return "image/heif";
        return null;
    }
}
