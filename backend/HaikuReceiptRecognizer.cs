using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ImageMagick;

namespace GeneralExpenses.Api;

public sealed class HaikuReceiptRecognizer(HttpClient client, IConfiguration config, ILogger<HaikuReceiptRecognizer> log)
    : IReceiptRecognizer
{
    private const long MaxItemAmount = 100_000_000;
    private const long MaxReceiptAmount = 250 * MaxItemAmount;
    private const long MaxUnitAmount = 10_000_000_000;
    private static readonly JsonSerializerOptions ProviderJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private static readonly JsonNode RequestTemplate = LoadTemplate();

    public async Task<RecognizedReceiptPhoto> RecognizeAsync(Stream photo, string contentType, CancellationToken ct)
    {
        var key = config["Timeweb:ApiKey"];
        if (string.IsNullOrWhiteSpace(key))
            throw new ReceiptException(503, "Распознавание фото не настроено. Позиции можно добавить вручную.");

        using var buffer = new MemoryStream();
        await photo.CopyToAsync(buffer, ct);
        var bytes = buffer.ToArray();
        FiscalQr? qr = null;
        try
        {
            var readSettings = new MagickReadSettings
            {
                Format = contentType switch
                {
                    "image/jpeg" => MagickFormat.Jpeg,
                    "image/png" => MagickFormat.Png,
                    "image/heif" => MagickFormat.Heic,
                    _ => throw new ReceiptException(415, "Поддерживаются фото JPEG, PNG и HEIC.")
                }
            };
            var info = new MagickImageInfo(bytes, readSettings);
            if ((ulong)info.Width * info.Height > 24_000_000)
                throw new ReceiptException(422, "Разрешение снимка слишком большое. Выберите фото до 24 мегапикселей.");
            var convertHeic = contentType == "image/heif";
            var readQr = config.GetValue("Timeweb:ReadFiscalQr", true);
            if (readQr || convertHeic)
            {
                using var image = new MagickImage(bytes, readSettings);
                image.AutoOrient();
                if (convertHeic)
                {
                    image.Resize(new MagickGeometry(3200, 3200) { Greater = true });
                    image.Strip();
                    image.Quality = 90;
                    bytes = image.ToByteArray(MagickFormat.Jpeg);
                    contentType = "image/jpeg";
                }
                if (readQr) qr = ReceiptFiscalQr.Read(image);
            }
        }
        catch (MagickException)
        {
            throw new ReceiptException(422, "Не удалось прочитать изображение. Выберите другое фото.");
        }
        if (qr is { IsPurchase: false }) throw NonPurchase();

        var payload = RequestTemplate.DeepClone();
        payload["messages"]![0]!["content"]![1]!["image_url"]!["url"] =
            $"data:{contentType};base64,{Convert.ToBase64String(bytes)}";
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.timeweb.ai/v1/chat/completions")
        {
            Content = JsonContent.Create(payload)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Trim());
        try
        {
            using var response = await client.SendAsync(request, ct);
            if (response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout)
                throw TimedOut();
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new ReceiptException(429, "Сервис распознавания перегружен. Повторите через несколько секунд.");
            response.EnsureSuccessStatusCode();
            var reply = await response.Content.ReadFromJsonAsync<GatewayReply>(ProviderJson, ct);
            var choice = reply?.Choices?.FirstOrDefault();
            if (choice?.FinishReason == "length")
                throw new ReceiptException(422, "Ответ не вместил весь чек. Разделите длинный чек на несколько снимков.");
            if (choice is not { FinishReason: "stop", Message.Content.Length: > 0 })
                throw InvalidReply();
            var receipt = JsonSerializer.Deserialize<ExtractedReceipt>(choice.Message.Content, ProviderJson);
            return ToPreview(receipt, qr);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw TimedOut();
        }
        catch (HttpRequestException error)
        {
            log.LogWarning("Ошибка Timeweb AI Gateway, HTTP {Status}.", error.StatusCode);
            throw new ReceiptException(503, "Сервис распознавания недоступен. Повторите позже или добавьте позиции вручную.");
        }
        catch (JsonException)
        {
            throw InvalidReply();
        }
    }

    private static RecognizedReceiptPhoto ToPreview(ExtractedReceipt? receipt, FiscalQr? qr)
    {
        if (receipt?.DocumentType is not ("purchase" or "bill" or "fragment" or "non_purchase" or "other") ||
            receipt.Items is null || receipt.Adjustments is null ||
            receipt.Items.Any(item => item is null) || receipt.Adjustments.Any(adjustment => adjustment is null))
            throw InvalidReply();
        if (receipt.DocumentType == "non_purchase") throw NonPurchase();
        if (receipt.DocumentType == "other")
            throw new ReceiptException(422, "Не удалось распознать позиции чека. Проверьте снимок.");
        if (receipt.Items.Length > 250)
            throw new ReceiptException(422, "Разделите длинный чек на несколько снимков.");

        var items = receipt.Items.Select(ToItem).ToArray();
        var printedTotal = Money(receipt.TotalKopecks, MaxReceiptAmount);
        var subtotal = Money(receipt.SubtotalKopecks, MaxReceiptAmount);
        var total = printedTotal ?? qr?.Amount;
        long? sum = items.Length > 0 && items.All(item => item.Amount.HasValue)
            ? items.Sum(item => item.Amount!.Value) : null;
        var itemDiscounts = items.Sum(item => item.Discount ?? 0);
        var adjustments = receipt.Adjustments.Select(adjustment => new ReceiptAdjustment(
            string.IsNullOrWhiteSpace(adjustment.Label) ? "Поправка по чеку" : adjustment.Label.Trim(),
            adjustment.AmountKopecks is >= -MaxReceiptAmount and <= MaxReceiptAmount ? adjustment.AmountKopecks : null,
            false, adjustment.IncludedInItems ||
                (sum.HasValue && sum == total && itemDiscounts > 0 && adjustment.AmountKopecks == -itemDiscounts))).ToArray();
        var warnings = new List<string>();
        if (printedTotal.HasValue && qr is not null && printedTotal != qr.Amount)
            warnings.Add("Итог на фото расходится с суммой из фискального QR-кода.");
        if (adjustments.Any(adjustment => adjustment.Amount is null))
            warnings.Add("Сверьте сумму и знак скидок, наценок или округления по фото.");
        var difference = sum - total;
        var applied = adjustments.Where(adjustment => !adjustment.IncludedInItems).ToArray();
        var explained = difference is not (null or 0) && applied.Length > 0 &&
            applied.All(adjustment => adjustment.Amount.HasValue) && sum + applied.Sum(adjustment => adjustment.Amount!.Value) == total;
        var hasEvidence = receipt.DocumentType is "purchase" or "bill" || total.HasValue;
        var category = ReceiptCategories.FromModel(receipt.ReceiptCategory.ValueKind == JsonValueKind.String
            ? receipt.ReceiptCategory.GetString() : null);
        return new(items, total, hasEvidence, adjustments, new(sum, difference, explained), printedTotal, qr?.Amount,
            [.. warnings], subtotal, category);
    }

    private static RecognizedReceiptItem ToItem(ExtractedItem item)
    {
        var quantity = item.Quantity is > 0 and < 1_000_000_000 &&
            item.Quantity.Value == decimal.Round(item.Quantity.Value, 6) ? item.Quantity : null;
        var price = Money(item.UnitPriceKopecks, MaxUnitAmount);
        var amount = Money(item.AmountKopecks, MaxItemAmount);
        var name = item.Name?.Trim() ?? "";
        var unit = item.Unit?.Trim().TrimEnd('.');
        if (unit?.Length > 16) unit = null;
        var warning = (name, amount, quantity, price) switch
        {
            ("" or { Length: > 100 }, _, _, _) => "Уточните название позиции по фото.",
            (_, null, _, _) => "Уточните сумму позиции по фото.",
            (_, _, null, _) => "Уточните количество по фото.",
            (_, _, decimal count, long unitPrice) when decimal.Round(count * unitPrice, 0, MidpointRounding.AwayFromZero) != amount
                => "Количество × цена расходится с напечатанной суммой. Проверьте позицию по фото.",
            _ => null
        };
        return new(name, quantity, price, warning, unit, amount,
            Money(item.OriginalUnitPriceKopecks, MaxUnitAmount), Money(item.DiscountKopecks, MaxItemAmount));
    }

    private static long? Money(long? value, long max) => value >= 0 && value <= max ? value : null;
    private static ReceiptException TimedOut() => new(504, "Сервис распознавания не ответил вовремя. Повторите для этого фото.");
    private static ReceiptException NonPurchase() => new(422, "Для импорта нужен чек покупки или гостевой счёт.");
    private static ReceiptException InvalidReply() => new(502, "Сервис вернул неполные данные чека. Повторите распознавание.");

    private static JsonNode LoadTemplate()
    {
        using var stream = typeof(HaikuReceiptRecognizer).Assembly
            .GetManifestResourceStream("GeneralExpenses.Api.ReceiptRecognitionRequest.json")!;
        return JsonNode.Parse(stream)!;
    }

    private sealed record GatewayReply(GatewayChoice[]? Choices);
    private sealed record GatewayChoice(string? FinishReason, GatewayMessage? Message);
    private sealed record GatewayMessage(string? Content);
    private sealed record ExtractedReceipt([property: JsonRequired] string DocumentType,
        [property: JsonRequired] ExtractedItem[] Items, [property: JsonRequired] long? TotalKopecks,
        [property: JsonRequired] long? SubtotalKopecks, [property: JsonRequired] ExtractedAdjustment[] Adjustments,
        [property: JsonPropertyName("receiptCategory")] JsonElement ReceiptCategory);
    private sealed record ExtractedItem([property: JsonRequired] string Name, [property: JsonRequired] decimal? Quantity,
        [property: JsonRequired] string? Unit, [property: JsonRequired] long? UnitPriceKopecks, [property: JsonRequired] long? AmountKopecks,
        long? OriginalUnitPriceKopecks, long? DiscountKopecks);
    private sealed record ExtractedAdjustment([property: JsonRequired] string Label,
        [property: JsonRequired] long? AmountKopecks, [property: JsonRequired] bool IncludedInItems);
}
