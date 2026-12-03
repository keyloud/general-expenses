using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System.Text.Json;

namespace GeneralExpenses.Api;

[ApiController]
[Route("api/receipts/{receiptId}")]
public sealed class ReceiptPhotoController(ReceiptStore store, IReceiptRecognizer recognizer) : ControllerBase
{
    private const int MaxPhotoBytes = 4 * 1024 * 1024;
    private const int MaxPhotosPerUpload = 5;
    private const int MaxUploadBytes = MaxPhotoBytes * MaxPhotosPerUpload + 256 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [HttpPost("imports/recognize")]
    [EnableRateLimiting("receipt-photos")]
    [RequestSizeLimit(MaxPhotoBytes + 8192)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxPhotoBytes)]
    public async Task<ActionResult<RecognizedReceiptPhoto>> Recognize(string receiptId, IFormFile photo, CancellationToken ct)
    {
        try
        {
            await store.EnsureCanImportAsync(receiptId, ct);
            await using var stream = photo.OpenReadStream();
            var type = await ReadPhotoTypeAsync(photo, stream, ct);
            return Ok(await recognizer.RecognizeAsync(stream, type, ct));
        }
        catch (ReceiptException error) { return Problem(statusCode: error.Status, title: error.Message); }
    }

    [HttpGet("photos")]
    public async Task<ActionResult<ReceiptPhotoDto[]>> List(string receiptId, CancellationToken ct)
    {
        try { return await store.ListPhotosAsync(receiptId, ct); }
        catch (ReceiptException error) { return Problem(statusCode: error.Status, title: error.Message); }
    }

    [HttpGet("photos/{photoId}")]
    public async Task<IActionResult> Download(string receiptId, string photoId, CancellationToken ct)
    {
        try
        {
            var photo = await store.ReadPhotoAsync(receiptId, photoId, ct);
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            return File(photo.Data, photo.ContentType);
        }
        catch (ReceiptException error) { return Problem(statusCode: error.Status, title: error.Message); }
    }

    [HttpPost("photos")]
    [RequestSizeLimit(MaxUploadBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxPhotoBytes)]
    public async Task<IActionResult> Attach(string receiptId, [FromForm] List<IFormFile> photos, CancellationToken ct)
    {
        try
        {
            await store.EnsureCanAttachPhotosAsync(receiptId, ct);
            await store.AttachPhotosAsync(receiptId, await ReadPhotosAsync(photos, ct), ct);
            return NoContent();
        }
        catch (ReceiptException error) { return Problem(statusCode: error.Status, title: error.Message); }
    }

    [HttpPost("items/import-with-photos")]
    [RequestSizeLimit(MaxUploadBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxPhotoBytes)]
    public async Task<ActionResult<ReceiptDto>> Import(string receiptId, [FromForm] string payload,
        [FromForm] List<IFormFile> photos, CancellationToken ct)
    {
        try
        {
            await store.EnsureCanAttachPhotosAsync(receiptId, ct);
            var request = JsonSerializer.Deserialize<ImportItemsRequest>(payload, Json);
            if (request is null) return Problem(statusCode: 400, title: "Некорректные данные импорта.");
            if (!TryValidateModel(request)) return ValidationProblem();
            return await store.ImportAsync(receiptId, request, ct, await ReadPhotosAsync(photos, ct));
        }
        catch (JsonException) { return Problem(statusCode: 400, title: "Некорректные данные импорта."); }
        catch (ReceiptException error) { return Problem(statusCode: error.Status, title: error.Message); }
    }

    private static async Task<ReceiptPhotoUpload[]> ReadPhotosAsync(List<IFormFile> photos, CancellationToken ct)
    {
        if (photos.Count is < 1 or > MaxPhotosPerUpload)
            throw new ReceiptException(400, "Выберите от одного до пяти снимков.");
        var result = new List<ReceiptPhotoUpload>(photos.Count);
        foreach (var photo in photos)
        {
            await using var stream = photo.OpenReadStream();
            var type = await ReadPhotoTypeAsync(photo, stream, ct);
            var data = new byte[(int)photo.Length];
            await stream.ReadExactlyAsync(data, ct);
            var fileName = Path.GetFileName(photo.FileName.Replace('\\', '/')).Trim();
            if (fileName.Length is < 1 or > 160 || fileName.Any(char.IsControl)) fileName = "Фото чека";
            result.Add(new(fileName, type, data));
        }
        return result.ToArray();
    }

    private static async Task<string> ReadPhotoTypeAsync(IFormFile photo, Stream stream, CancellationToken ct)
    {
        if (photo.Length is < 12 or > MaxPhotoBytes) throw new ReceiptException(400, "Выберите фото размером до 4 МБ.");
        var signature = new byte[12];
        await stream.ReadExactlyAsync(signature, ct);
        stream.Position = 0;
        return PhotoType(signature) ?? throw new ReceiptException(415, "Поддерживаются фото JPEG, PNG и HEIC.");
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
