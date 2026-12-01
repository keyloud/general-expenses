using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace GeneralExpenses.Api;

public record RecognizedReceiptItem(string Name, decimal? Quantity, long? UnitAmount, string? Warning,
    string? Unit = null, long? Amount = null, long? OriginalUnitAmount = null, long? Discount = null);
public record ReceiptOcrAdjustment(string Label, long? Amount, bool ForItem, bool IncludedInItems = false);
public record ReceiptOcrValidation(long? ItemsTotal, long? Difference, bool ExplainedByAdjustments);
public record RecognizedReceiptPhoto(RecognizedReceiptItem[] Items, long? Total, bool HasReceiptEvidence,
    ReceiptOcrAdjustment[]? Adjustments = null, ReceiptOcrValidation? Validation = null,
    long? PrintedTotal = null, long? QrTotal = null, string[]? Warnings = null,
    long? Subtotal = null, bool HasRetailTable = false);

public interface IReceiptRecognizer
{
    Task<RecognizedReceiptPhoto> RecognizeAsync(Stream photo, string contentType, CancellationToken ct);
}

internal sealed record OcrTextLine(string Text, double Confidence, int[][] Points);
internal sealed record OcrPage(OcrTextLine[] Lines, OcrQrImage? QrImage = null);

public sealed class PaddleReceiptRecognizer(HttpClient client, IConfiguration config, ILogger<PaddleReceiptRecognizer> log)
    : IReceiptRecognizer
{
    public async Task<RecognizedReceiptPhoto> RecognizeAsync(Stream photo, string contentType, CancellationToken ct)
    {
        var address = config["PaddleOcr:Endpoint"] ?? "http://127.0.0.1:8765";
        if (!Uri.TryCreate(address, UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme is not ("http" or "https"))
            throw new ReceiptException(503, "Проверьте адрес локального сервиса PaddleOCR.");
        try
        {
            // Сервис получает только фото. Права на чек и разбор денег остаются в ASP.NET.
            using var content = new StreamContent(photo);
            content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            var readQr = config.GetValue("PaddleOcr:ReadFiscalQr", true);
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint, "/recognize")) { Content = content };
            if (readQr) request.Headers.Add("X-Receipt-QR", "1");
            using var response = await client.SendAsync(request, ct);
            if (response.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.BadRequest)
                throw new ReceiptException(422, "Не удалось прочитать изображение. Выберите другое фото.");
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new ReceiptException(429, "Распознаётся другое фото. Повторите через несколько секунд.");
            response.EnsureSuccessStatusCode();
            var page = await response.Content.ReadFromJsonAsync<OcrPage>(ct);
            if (page?.Lines is null)
                throw new ReceiptException(502, "Получен неожиданный ответ PaddleOCR.");
            return ReceiptOcrParser.Parse(page.Lines, readQr ? ReceiptFiscalQr.Read(page.QrImage) : null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ReceiptException(504, "Распознавание заняло слишком много времени. Повторите для этого фото.");
        }
        catch (HttpRequestException error)
        {
            log.LogWarning("Ошибка сервиса PaddleOCR, HTTP {Status}.", error.StatusCode);
            throw new ReceiptException(503, "PaddleOCR недоступен. Позиции можно добавить вручную.");
        }
        catch (JsonException)
        {
            throw new ReceiptException(502, "Получен неожиданный ответ PaddleOCR.");
        }
    }
}
