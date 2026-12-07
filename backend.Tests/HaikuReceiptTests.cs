using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GeneralExpenses.Api;
using ImageMagick;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ZXing;
using ZXing.QrCode;

public sealed class HaikuReceiptTests
{
    [Fact]
    public async Task CategoryDoesNotRequireAnotherGatewayCall()
    {
        var cases = new (object? Value, ReceiptCategory Expected)[]
        {
            ("restaurant", ReceiptCategory.Restaurant), ("retail", ReceiptCategory.Retail), ("bar", ReceiptCategory.Bar),
            ("travel", ReceiptCategory.Travel), ("home_and_repair", ReceiptCategory.HomeAndRepair),
            ("entertainment", ReceiptCategory.Entertainment), ("other", ReceiptCategory.Other),
            ("unknown", ReceiptCategory.Other), (42, ReceiptCategory.Other), (null, ReceiptCategory.Other)
        };
        foreach (var (value, expected) in cases)
        {
            using var gateway = new Gateway(JsonSerializer.Serialize(new
            {
                document_type = "purchase", receiptCategory = value,
                items = new[] { new { name = "Позиция", quantity = 1, unit = "шт.", unit_price_kopecks = 100, amount_kopecks = 100 } },
                total_kopecks = 100, subtotal_kopecks = 100, adjustments = Array.Empty<object>()
            }));
            var result = await Recognize(gateway, MakePng());
            Assert.Equal(expected, result.ReceiptCategory);
            Assert.Equal(100, Assert.Single(result.Items).Amount);
            Assert.Equal(1, gateway.Calls);
            var schema = gateway.Payload.GetProperty("response_format").GetProperty("json_schema").GetProperty("schema");
            Assert.Contains(schema.GetProperty("required").EnumerateArray(), p => p.GetString() == "receiptCategory");
            Assert.Equal(7, schema.GetProperty("properties").GetProperty("receiptCategory").GetProperty("enum").GetArrayLength());
        }
    }

    [Fact]
    public async Task DetectsSummaryDiscountAlreadyAppliedToItem()
    {
        using var gateway = new Gateway("""
            {"document_type":"purchase","items":[{"name":"Чай","quantity":1,"unit":"шт","unit_price_kopecks":9500,
             "amount_kopecks":9500,"original_unit_price_kopecks":10000,"discount_kopecks":500}],
             "total_kopecks":9500,"subtotal_kopecks":null,
             "adjustments":[{"label":"Скидка на чек","amount_kopecks":-500,"included_in_items":false}]}
            """);
        var result = await Recognize(gateway, MakePng());

        Assert.True(Assert.Single(result.Adjustments).IncludedInItems);
        Assert.Equal(0, result.Validation.Difference);
    }

    [Fact]
    public async Task SendsOriginalPhotoAndKeepsWeightsAndPrintedAmounts()
    {
        var image = MakePng();
        using var gateway = new Gateway("""
            {"document_type":"purchase","items":[
                {"name":"Карпаччо","quantity":0.188,"unit":"кг.","unit_price_kopecks":184900,"amount_kopecks":34761},
                {"name":"Пробник","quantity":1,"unit":"шт.","unit_price_kopecks":0,"amount_kopecks":0},
                {"name":"Пробник","quantity":1,"unit":"шт.","unit_price_kopecks":null,"amount_kopecks":0},
                {"name":"Чай","quantity":2,"unit":null,"unit_price_kopecks":3000,"amount_kopecks":5900}
            ],"total_kopecks":40661,"subtotal_kopecks":null,"adjustments":[]}
            """);
        var result = await Recognize(gateway, image);

        Assert.Equal("https://api.timeweb.ai/v1/chat/completions", gateway.Url);
        Assert.Equal("Bearer", gateway.Scheme);
        Assert.Equal("anthropic/claude-haiku-5-5", gateway.Payload.GetProperty("model").GetString());
        Assert.Equal("disabled", gateway.Payload.GetProperty("thinking").GetProperty("type").GetString());
        Assert.Equal("json_schema", gateway.Payload.GetProperty("response_format").GetProperty("type").GetString());
        var attachment = gateway.Payload.GetProperty("messages")[0].GetProperty("content")[1].GetProperty("image_url");
        Assert.Equal("data:image/png;base64," + Convert.ToBase64String(image), attachment.GetProperty("url").GetString());
        Assert.Equal(new long?[] { 34761, 0, 0, 5900 }, result.Items.Select(item => item.Amount));
        Assert.Equal(new[] { "Карпаччо", "Пробник", "Пробник", "Чай" }, result.Items.Select(item => item.Name));
        Assert.Equal(.188m, result.Items[0].Quantity);
        Assert.Equal("кг", result.Items[0].Unit);
        Assert.Equal(0, result.Validation.Difference);
        Assert.NotNull(result.Items[3].Warning);
    }

    [Fact]
    public async Task ReadsIndependentQrAndReconcilesOnlyUnappliedAdjustments()
    {
        var image = MakePng("t=20261201T1420&s=179.98&fn=9280440000000000&i=911&fp=1234567890&n=1");
        using var gateway = new Gateway("""
            {"document_type":"purchase","items":[{"name":"Чай","quantity":1,"unit":"шт","unit_price_kopecks":18000,"amount_kopecks":18000}],
             "total_kopecks":17999,"subtotal_kopecks":18000,"adjustments":[
                 {"label":"Скидка","amount_kopecks":-20,"included_in_items":true},
                 {"label":"Округление","amount_kopecks":-1,"included_in_items":false}]}
            """);
        var result = await Recognize(gateway, image);

        Assert.Equal(17998, result.QrTotal);
        Assert.Equal(17999, result.PrintedTotal);
        Assert.Equal(1, result.Validation.Difference);
        Assert.True(result.Validation.ExplainedByAdjustments);
        Assert.Contains("QR", Assert.Single(result.Warnings));
    }

    [Theory]
    [InlineData("non_purchase")]
    [InlineData("other")]
    public async Task RejectsDocumentsOutsideReceiptImport(string document)
    {
        using var gateway = new Gateway(JsonSerializer.Serialize(new
        {
            document_type = document, items = Array.Empty<object>(), total_kopecks = 100, subtotal_kopecks = 100,
            adjustments = Array.Empty<object>()
        }));
        var error = await Assert.ThrowsAsync<ReceiptException>(() => Recognize(gateway, MakePng()));
        Assert.Equal(422, error.Status);
    }

    [Theory]
    [InlineData(HttpStatusCode.GatewayTimeout, "stop", 504)]
    [InlineData(HttpStatusCode.TooManyRequests, "stop", 429)]
    [InlineData(HttpStatusCode.OK, "length", 422)]
    [InlineData(HttpStatusCode.OK, "stop", 502)]
    public async Task ReportsGatewayErrorsWithoutImportingPartialResults(HttpStatusCode status, string finishReason, int expected)
    {
        using var gateway = new Gateway("{", status, finishReason);
        var error = await Assert.ThrowsAsync<ReceiptException>(() => Recognize(gateway, MakePng()));
        Assert.Equal(expected, error.Status);
    }

    [Fact]
    public async Task ConvertsHeicToJpegBeforeSendingToHaiku()
    {
        var image = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "receipt-photo.heic"));
        using var gateway = new Gateway("""
            {"document_type":"fragment","items":[],"total_kopecks":null,"subtotal_kopecks":null,"adjustments":[]}
            """);
        await Recognize(gateway, image, "image/heif");

        var attachment = gateway.Payload.GetProperty("messages")[0].GetProperty("content")[1].GetProperty("image_url");
        Assert.StartsWith("data:image/jpeg;base64,/9j/", attachment.GetProperty("url").GetString());
    }

    private static async Task<RecognizedReceiptPhoto> Recognize(Gateway gateway, byte[] image, string mime = "image/png")
    {
        using var client = new HttpClient(gateway, disposeHandler: false);
        using var photo = new MemoryStream(image);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Timeweb:ApiKey"] = "test-key"
        }).Build();
        return await new HaikuReceiptRecognizer(client, config, NullLogger<HaikuReceiptRecognizer>.Instance)
            .RecognizeAsync(photo, mime, default);
    }

    private static byte[] MakePng(string? qr = null)
    {
        if (qr is null)
        {
            using var blank = new MagickImage(MagickColors.White, 24, 24);
            return blank.ToByteArray(MagickFormat.Png);
        }
        var matrix = new QRCodeWriter().encode(qr, BarcodeFormat.QR_CODE, 240, 240);
        var gray = new byte[matrix.Width * matrix.Height];
        for (var y = 0; y < matrix.Height; y++)
        for (var x = 0; x < matrix.Width; x++)
            gray[y * matrix.Width + x] = matrix[x, y] ? (byte)0 : (byte)255;
        using var image = new MagickImage(gray, new MagickReadSettings
        {
            Format = MagickFormat.Gray, Depth = 8, Width = (uint)matrix.Width, Height = (uint)matrix.Height
        });
        return image.ToByteArray(MagickFormat.Png);
    }

    private sealed class Gateway(string json, HttpStatusCode status = HttpStatusCode.OK, string finishReason = "stop")
        : HttpMessageHandler
    {
        public JsonElement Payload { get; private set; }
        public string? Url { get; private set; }
        public string? Scheme { get; private set; }
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Url = request.RequestUri?.AbsoluteUri;
            Calls++;
            Scheme = request.Headers.Authorization?.Scheme;
            Payload = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            return new(status)
            {
                Content = JsonContent.Create(new { choices = new[] { new { finish_reason = finishReason, message = new { content = json } } } })
            };
        }
    }
}
