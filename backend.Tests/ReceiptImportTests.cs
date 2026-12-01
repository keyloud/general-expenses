using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.IO.Compression;
using GeneralExpenses.Api;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ZXing;
using ZXing.QrCode;

public sealed class ReceiptImportTests
{
    [Fact]
    public async Task PaddleResultJoinsWrappedNamesAndKeepsRepeatedPurchases()
    {
        using var http = new HttpClient(new PaddleFixture());
        var recognizer = new PaddleReceiptRecognizer(http, new ConfigurationBuilder().Build(),
            NullLogger<PaddleReceiptRecognizer>.Instance);
        using var image = new MemoryStream([1, 2, 3]);
        var result = await recognizer.RecognizeAsync(image, "image/png", default);

        Assert.True(result.HasReceiptEvidence);
        Assert.Equal(121001, result.Total);
        Assert.Equal(new[] { "Пиво 0.33 л", "Пицца по-домашнему", "Пиво 0.33 л" }, result.Items.Select(item => item.Name));
        Assert.Equal(new long?[] { 48000, 49001, 24000 }, result.Items.Select(item => item.Amount));
        Assert.All(result.Items, item => Assert.Null(item.UnitAmount));
        Assert.Equal(new decimal?[] { 2, 2, 1 }, result.Items.Select(item => item.Quantity));
        Assert.NotNull(result.Items[1].Warning);
    }

    [Fact]
    public async Task PricesOnAMenuDoNotProvideReceiptEvidence()
    {
        using var http = new HttpClient(new PaddleFixture(menu: true));
        var recognizer = new PaddleReceiptRecognizer(http, new ConfigurationBuilder().Build(),
            NullLogger<PaddleReceiptRecognizer>.Instance);
        using var image = new MemoryStream([1, 2, 3]);
        var result = await recognizer.RecognizeAsync(image, "image/png", default);
        Assert.False(result.HasReceiptEvidence);
        Assert.Null(result.Total);
    }

    [Theory]
    [InlineData(true, "000")]
    [InlineData(false, "ООО")]
    public async Task BusinessSubtotalsAreExcludedButGrandTotalIsRead(bool hasSummaryHeader, string companyType)
    {
        var lines = new List<object>
        {
            Line("Наименование", 10, 10), Line("Кол-во", 200, 10), Line("Сумма", 280, 10),
            Line("Обед", 10, 40), Line("1", 200, 40), Line("3 660,00", 280, 40),
        };
        if (hasSummaryHeader)
        {
            lines.Add(Line("Итого по предприятиям с учетом скидок/надб", 10, 80, 330));
            lines.Add(Line("авок:", 10, 100));
        }
        lines.AddRange([
            Line("Сумма по " + companyType, 10, 130), Line("0,00", 280, 130),
            Line("Сумма по ИП", 10, 150), Line("3 660,00", 280, 150),
            Line("ИТОГО К ОПЛАТЕ:", 10, 175), Line("3 660,00", 280, 175),
        ]);
        using var http = new HttpClient(new PaddleFixture(recognizedLines: lines.ToArray()));
        var recognizer = new PaddleReceiptRecognizer(http, new ConfigurationBuilder().Build(),
            NullLogger<PaddleReceiptRecognizer>.Instance);
        using var image = new MemoryStream([1, 2, 3]);
        var result = await recognizer.RecognizeAsync(image, "image/png", default);

        var item = Assert.Single(result.Items);
        Assert.Equal("Обед", item.Name);
        Assert.Equal(366000, item.Amount);
        Assert.Equal(366000, result.Total);
    }

    [Fact]
    public async Task FiscalTableKeepsDecimalQuantitiesAndExplainsAnExplicitDiscount()
    {
        var result = await Recognize([
            Line("КАССОВЫЙ ЧЕК / ПРИХОД", 10, 10), Line("ФФД 1.2", 10, 35),
            Line("Наименование", 10, 60), Line("Кол-во", 200, 60), Line("Цена", 300, 60), Line("Сумма", 400, 60),
            Line("[М+] Яблоки Red Chief", 10, 90), Line("0,420 кг", 200, 90), Line("3O0,00", 300, 90), Line("126,00", 400, 90),
            Line("010460123456789021abcdef", 10, 115),
            Line("НДС 20%", 10, 140), Line("21,00", 400, 140),
            Line("Общая скидка", 10, 165), Line("-6,00 ₽", 400, 165),
            Line("ИТОГО К ОПЛАТЕ:", 10, 190), Line("120,00", 400, 190),
            Line("Безналичными", 10, 215), Line("120,00", 400, 215),
        ]);
        var item = Assert.Single(result.Items);
        Assert.Equal("Яблоки Red Chief", item.Name);
        Assert.Equal(.420m, item.Quantity);
        Assert.Equal("кг", item.Unit);
        Assert.Equal(30000, item.UnitAmount);
        Assert.Equal(12600, item.Amount);
        Assert.Equal(12000, result.Total);
        Assert.Equal(600, result.Validation!.Difference);
        Assert.True(result.Validation.ExplainedByAdjustments);
        Assert.Equal(-600, Assert.Single(result.Adjustments!).Amount);
    }

    [Fact]
    public async Task GuestBillReadsMultilineDetailsAndKeepsAmbiguousValuesEmpty()
    {
        var result = await Recognize([
            Line("Гостевой счёт #11", 10, 10),
            Line("Сыр Brand O", 10, 40), Line("590,00 × 0,225 кг = 132,75", 10, 65, 260),
            Line("Булочка", 10, 95), Line("Количество: 2", 10, 120),
            Line("Ед. изм.: шт.", 10, 145), Line("Цена: І0,00", 10, 170), Line("Сумма: 20,00", 10, 195),
            Line("Напиток", 10, 225), Line("2 × 300 = 600,00", 10, 250),
            Line("Итого:", 10, 280), Line("752,75", 400, 280),
        ]);
        Assert.Collection(result.Items, item =>
        {
            Assert.Equal("Сыр Brand O", item.Name);
            Assert.Equal(.225m, item.Quantity);
            Assert.Equal(59000, item.UnitAmount);
            Assert.Equal(13275, item.Amount);
        }, item =>
        {
            Assert.Equal(2m, item.Quantity);
            Assert.Equal("шт", item.Unit);
            Assert.Equal(1000, item.UnitAmount);
            Assert.Equal(2000, item.Amount);
        }, item =>
        {
            Assert.Null(item.Quantity);
            Assert.Null(item.UnitAmount);
            Assert.Equal(60000, item.Amount);
            Assert.NotNull(item.Warning);
        });
        Assert.Equal(0, result.Validation!.Difference);
    }

    [Fact]
    public async Task MalformedOcrAndIncompleteAmountsDoNotInventValues()
    {
        var result = await Recognize([
            new { text = "Неверный блок", confidence = 1, points = new[] { new[] { int.MaxValue, 0 } } },
            Line("КАССОВЫЙ ЧЕК", 10, 10),
            Line("Товар", 10, 40), Line("Количество", 200, 40), Line("Цена", 300, 40), Line("Сумма", 400, 40),
            Line("Йогурт", 10, 70), Line("затемнено", 200, 70), Line("200,00", 300, 70),
            Line("ИТОГО:", 10, 100), Line("400,00", 400, 100),
        ]);
        var item = Assert.Single(result.Items);
        Assert.Null(item.Quantity);
        Assert.Equal(20000, item.UnitAmount);
        Assert.Null(item.Amount);
        Assert.NotNull(item.Warning);
        Assert.Null(result.Validation!.Difference);
    }

    [Fact]
    public async Task ContinuedSellerSectionsDoNotTurnTheLastSubtotalIntoAGrandTotal()
    {
        var result = await Recognize([
            Line("ООО Ромашка", 10, 10), Line("Кофе", 10, 40), Line("150,00", 280, 40),
            Line("Итого:", 10, 65), Line("150,00", 280, 65),
            Line("ИП Иванов", 10, 95), Line("Булочка", 10, 120), Line("200,00", 280, 120),
            Line("Итого:", 10, 150), Line("200,00", 280, 150),
        ]);
        Assert.Equal(new[] { "Кофе", "Булочка" }, result.Items.Select(item => item.Name));
        Assert.Null(result.Total);
        Assert.NotEmpty(result.Warnings!);
    }

    [Fact]
    public async Task JoinedCellsKeepAnExactAmountAndSurchargeWithoutInventingQuantity()
    {
        var result = await Recognize([
            Line("Пречек", 10, 10),
            Line("Навеска 0,125 кг 200,00 25,00", 10, 40, 380),
            Line("Напиток 2 150,00 300,00", 10, 70, 380),
            Line("Наценка на чек", 10, 100), Line("5,00", 400, 100),
            Line("К оплате:", 10, 130), Line("330,00", 400, 130)
        ]);
        Assert.Equal(.125m, result.Items[0].Quantity);
        Assert.Equal(2500, result.Items[0].Amount);
        Assert.Equal("Напиток", result.Items[1].Name);
        Assert.Null(result.Items[1].Quantity);
        Assert.Equal(30000, result.Items[1].Amount);
        Assert.Equal(500, Assert.Single(result.Adjustments!).Amount);
        Assert.True(result.Validation!.ExplainedByAdjustments);
    }

    [Theory]
    [InlineData("КАССОВЫЙ ЧЕК / ВОЗВРАТ ПРИХОДА")]
    [InlineData("Чек коррекции")]
    public async Task RejectsReturnsAndCorrections(string header)
    {
        var error = await Assert.ThrowsAsync<ReceiptException>(() => Recognize([Line(header, 10, 10)]));
        Assert.Equal(422, error.Status);
    }

    [Theory]
    [InlineData("https://example.com/tips?s=179.99", null)]
    [InlineData("t=20261201T1420&s=179.99&fn=9280440000000000&i=911&fp=1234567890&n=1", 17999)]
    public async Task DecodesOnlyFiscalQrAndKeepsConflictingPrintedTotal(string payload, int? expected)
    {
        var result = await Recognize([
            Line("Чай", 10, 10), Line("180,00", 280, 10),
            Line("Итого:", 10, 40), Line("180,00", 280, 40),
        ], MakeQr(payload));
        Assert.Equal(expected, result.QrTotal);
        Assert.Equal(18000, result.Total);
        Assert.Equal(expected.HasValue, result.Warnings!.Any());
    }

    [Fact]
    public async Task FiscalQrSuppliesTotalWhenThePrintedLineIsMissing()
    {
        var result = await Recognize([Line("Чай", 10, 10), Line("180,00", 280, 10)],
            MakeQr("t=20261201T142015&s=180.00&fn=9280440000000000&i=911&fp=1234567890&n=1"));
        Assert.Null(result.PrintedTotal);
        Assert.Equal(18000, result.Total);
        Assert.Equal(0, result.Validation!.Difference);
        Assert.True(result.HasReceiptEvidence);
    }

    [Fact]
    public async Task RetailPhotoMatchesPrintedSubtotalRoundingAndFiscalQr()
    {
        // Реальные блоки PaddleOCR с приложенной фотографии, включая наклон,
        // разорванный заголовок таблицы и рекламу после фискальных реквизитов.
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "retail-two-line-receipt.json");
        var lines = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(fixture));
        var result = await Recognize(lines.EnumerateArray().Cast<object>().ToArray(),
            MakeQr("t=20170727T1232&s=766.00&fn=9280440000000000&i=911&fp=1234567890&n=1"));

        Assert.True(result.HasRetailTable);
        Assert.Equal(new long?[] { 28405, 9405, 9405, 17079, 6741, 5613, 0 },
            result.Items.Select(item => item.Amount));
        Assert.Equal(new decimal?[] { 1, 1, 1, .722m, .285m, .425m, 1 },
            result.Items.Select(item => item.Quantity));
        Assert.All(result.Items.Skip(3).Take(3), item => Assert.Equal("кг", item.Unit));
        Assert.Equal(29900, result.Items[0].OriginalUnitAmount);
        Assert.Equal(28405, result.Items[0].UnitAmount);
        Assert.Equal(1495, result.Items[0].Discount);
        Assert.Contains("артикула", result.Items[1].Warning);
        Assert.Contains("артикула", result.Items[2].Warning);
        Assert.Equal(0, result.Items[^1].UnitAmount);
        Assert.Equal(76648, result.Subtotal);
        Assert.Equal(76648, result.Validation!.ItemsTotal);
        Assert.Equal(76600, result.PrintedTotal);
        Assert.Equal(76600, result.QrTotal);
        Assert.Equal(76600, result.Total);
        Assert.Equal(48, result.Validation.Difference);
        Assert.True(result.Validation.ExplainedByAdjustments);
        Assert.Collection(result.Adjustments!, discount =>
        {
            Assert.Equal(-6534, discount.Amount);
            Assert.True(discount.IncludedInItems);
        }, rounding =>
        {
            Assert.Equal("Округление", rounding.Label);
            Assert.Equal(-48, rounding.Amount);
            Assert.False(rounding.IncludedInItems);
        });
        Assert.Empty(result.Warnings!);
    }

    [Fact]
    public async Task RestaurantPhotoReadsJoinedColumnsAndIgnoresBackgroundAndSubtotal()
    {
        // Геометрия блоков с фотографии сохраняет наклон, фон и объединённые колонки.
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "restaurant-joined-columns.json");
        var lines = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(fixture));
        var result = await Recognize(lines.EnumerateArray().Cast<object>().ToArray());

        Assert.True(result.HasReceiptEvidence);
        Assert.False(result.HasRetailTable);
        Assert.Equal(new long?[] { 45000, 69000, 62000, 70000, 85000, 90000, 0, 300000,
            288000, 144000, 220000, 59000, 25000, 40000, 79000, 25000 },
            result.Items.Select(item => item.Amount));
        Assert.Equal(new decimal?[] { 1, 1, 1, 1, 1, 6, 8, 6, 2, 4, 1, 1, 2, 1, 1, 1 },
            result.Items.Select(item => item.Quantity));
        Assert.EndsWith("курицей", result.Items[0].Name);
        Assert.Equal("Пинта креветок", result.Items[1].Name);
        Assert.Equal("Мидии запеченные в сливочном соусе", result.Items[3].Name);
        Assert.Equal("Брюмастер Рэд Эль 1 пинта", result.Items[7].Name);
        Assert.Equal("порц. по 0,3 л", result.Items[8].Unit);
        Assert.Equal("Просекко 0,75 л", result.Items[10].Name);
        Assert.Equal("Коктейль Апероль Спритц", result.Items[11].Name);
        Assert.Equal("Оливки", result.Items[12].Name);
        Assert.Equal(12500, result.Items[12].UnitAmount);
        Assert.Equal("шт", result.Items[12].Unit);
        Assert.NotNull(result.Items[12].Warning);
        Assert.Equal(1601000, result.Subtotal);
        Assert.Equal(1601000, result.PrintedTotal);
        Assert.Equal(0, result.Validation!.Difference);
    }

    [Fact]
    public async Task FiscalElectronicsPhotoKeepsFormulaItemsAndExcludesTheCashbackPreamble()
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "fiscal-formula-items.json");
        var lines = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(fixture));
        var result = await Recognize(lines.EnumerateArray().Cast<object>().ToArray());

        Assert.True(result.HasReceiptEvidence);
        Assert.Equal(new long?[] { 56098, 215422, 136030, 7223100, 1331120, 0, 197800, 163100 },
            result.Items.Select(item => item.Amount));
        Assert.All(result.Items, item => Assert.Equal(1m, item.Quantity));
        Assert.Contains("Rocket", result.Items[0].Name, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("iPhone", result.Items[3].Name, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("180 дней", result.Items[4].Name);
        Assert.Contains("финансовая", result.Items[^1].Name, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("FinProtection", result.Items[^1].Name, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(9322670, result.PrintedTotal);
        Assert.Equal(9322670, result.Validation!.ItemsTotal);
        Assert.Equal(0, result.Validation.Difference);
    }

    [Fact]
    public async Task ReorderedRetailColumnsKeepDuplicatesAndApplyOnlyTheRemainingDiscount()
    {
        var result = await Recognize([
            Line("КАССОВЫЙ ЧЕК", 10, 10),
            Line("Кол-во", 10, 40), Line("Цена", 110, 40), Line("Цена со скидкой", 210, 40, 110),
            Line("Скидка", 350, 40), Line("Стоимость", 450, 40), Line("НДС", 550, 40),
            Line("001025 Конфеты", 10, 65),
            Line("*2", 10, 90), Line("50,00", 110, 90), Line("45,00", 210, 90, 110),
            Line("5,00", 350, 90), Line("90,00", 450, 90), Line("20%", 550, 90),
            Line("001025 Конфеты", 10, 115),
            Line("*2", 10, 140), Line("50,00", 110, 140), Line("45,00", 210, 140, 110),
            Line("5,00", 350, 140), Line("90,00", 450, 140), Line("20%", 550, 140),
            Line("Скидка: 20,00", 10, 165, 140),
            Line("Общая скидка: 5,00", 10, 190), Line("Подытог: 180,00", 250, 190),
            Line("Наличными: 0,00 Итого: 175,00 Сдача: 0,00", 10, 215, 460),
        ]);
        Assert.Equal(new[] { "Конфеты", "Конфеты" }, result.Items.Select(item => item.Name));
        Assert.All(result.Items, item => Assert.Equal(9000, item.Amount));
        Assert.Equal(18000, result.Subtotal);
        Assert.Equal(17500, result.Total);
        Assert.True(result.Validation!.ExplainedByAdjustments);
        Assert.Equal(-500, Assert.Single(result.Adjustments!, adjustment => !adjustment.IncludedInItems).Amount);
    }

    [Fact]
    public async Task DoesNotGuessTheSignOfAnUnreconciledRoundingOrAReadFailure()
    {
        var result = await Recognize([
            Line("Цена", 10, 10), Line("Скидка", 110, 10), Line("Цена со скидкой", 210, 10),
            Line("Кол-во", 310, 10), Line("Итого", 410, 10), Line("НДС", 510, 10),
            Line("123456 Груши 1 кг", 10, 40),
            Line("100,00", 10, 65), Line("нечётко", 210, 65), Line("*0,40", 310, 65), Line("38,00", 410, 65),
            Line("Округление: 0,40 Подытог: 38,00", 10, 90, 370),
            Line("К оплате:", 10, 115), Line("39,00", 410, 115)
        ]);
        var item = Assert.Single(result.Items);
        Assert.Equal(.4m, item.Quantity);
        Assert.Equal("кг", item.Unit);
        Assert.Null(item.UnitAmount);
        Assert.Equal(3800, item.Amount);
        Assert.NotNull(item.Warning);
        Assert.Null(Assert.Single(result.Adjustments!).Amount);
        Assert.False(result.Validation!.ExplainedByAdjustments);
        Assert.Contains(result.Warnings!, warning => warning.Contains("округления"));
    }

    [Fact]
    public async Task ReadsAJoinedPriceRowAndDistinguishesEqualItemAndOverallDiscounts()
    {
        var result = await Recognize([
            Line("Цена без скидки", 10, 10, 95), Line("Скидка", 120, 10), Line("Цена со скидкой", 210, 10, 96),
            Line("Кол-во", 320, 10), Line("Итог", 420, 10), Line("НДС", 520, 10),
            Line("000123 Молоко", 10, 40),
            Line("50,00 -5,00 45,00 *1 45,00 А", 10, 65, 540),
            Line("Скидка: 5,00", 10, 90, 145),
            Line("Скидка на чек: 5,00 Подытог: 40,00", 10, 115, 350),
            Line("Округление: 0,02 Итого: 40,02", 10, 140, 300),
        ]);
        var item = Assert.Single(result.Items);
        Assert.Equal("Молоко", item.Name);
        Assert.Equal(4500, item.Amount);
        Assert.Equal(500, item.Discount);
        Assert.Equal(4002, result.Total);
        Assert.Equal(new long?[] { -500, -500, 2 }, result.Adjustments!.Select(adjustment => adjustment.Amount));
        Assert.Equal(new[] { true, false, false }, result.Adjustments!.Select(adjustment => adjustment.IncludedInItems));
        Assert.True(result.Validation!.ExplainedByAdjustments);
        Assert.Empty(result.Warnings!);
    }

    private static async Task<RecognizedReceiptPhoto> Recognize(object[] lines, object? qrImage = null)
    {
        using var http = new HttpClient(new PaddleFixture(recognizedLines: lines, qrImage: qrImage, expectQr: qrImage is not null));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
                ["PaddleOcr:ReadFiscalQr"] = qrImage is null ? "false" : null
        }).Build();
        var recognizer = new PaddleReceiptRecognizer(http, config, NullLogger<PaddleReceiptRecognizer>.Instance);
        using var image = new MemoryStream([1, 2, 3]);
        return await recognizer.RecognizeAsync(image, "image/png", default);
    }

    private static object MakeQr(string content)
    {
        var matrix = new QRCodeWriter().encode(content, BarcodeFormat.QR_CODE, 256, 256);
        var pixels = new byte[matrix.Width * matrix.Height];
        for (var y = 0; y < matrix.Height; y++)
            for (var x = 0; x < matrix.Width; x++)
                pixels[y * matrix.Width + x] = matrix[x, y] ? (byte)0 : (byte)255;
        using var compressed = new MemoryStream();
        using (var stream = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true)) stream.Write(pixels);
        return new { Width = matrix.Width, Height = matrix.Height, CompressedGray = compressed.ToArray() };
    }

    private static object Line(string text, int x, int y, int w = 75) => new
    {
        text, confidence = 0.99, points = new[] { new[] { x, y }, [x + w, y], [x + w, y + 18], [x, y + 18] }
    };

    private sealed class PaddleFixture(bool menu = false, object[]? recognizedLines = null, object? qrImage = null,
        bool expectQr = true) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("http://127.0.0.1:8765/recognize", request.RequestUri!.AbsoluteUri);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("image/png", request.Content!.Headers.ContentType!.MediaType);
            Assert.Equal(expectQr, request.Headers.Contains("X-Receipt-QR"));
            Assert.Equal(new byte[] { 1, 2, 3 }, await request.Content.ReadAsByteArrayAsync(cancellationToken));
            var lines = recognizedLines ?? (menu
                ? new[] { Line("Меню", 10, 10), Line("Пиво", 10, 40), Line("240,00", 280, 40) }
                : [
                    Line("Блюдо", 10, 10), Line("Кол-во", 200, 10), Line("CyмMa", 280, 10),
                    Line("Пиво 0.", 10, 40), Line("2,00", 200, 40), Line("480,00", 280, 40),
                    Line("33n", 10, 60), Line("1234567890123", 10, 80),
                    Line("Пицца по-", 10, 100), Line("2,00", 200, 100), Line("490,01", 280, 100),
                    Line("домашнему", 10, 120),
                    Line("Пиво 0.33л", 10, 150), Line("1,00", 200, 150), Line("240,00", 280, 150),
                    Line("Bcero:", 10, 180), Line("1 210,01", 280, 180)
                ]);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { lines, qrImage })
            };
        }
    }
}

public sealed partial class PostgresTests
{
    [PostgresFact]
    public async Task ReceiptImportIsAtomicAndRepeatingTheRequestDoesNotDuplicateItems()
    {
        await using var database = await TestDatabase.CreateAsync();
        var before = await database.Run(store => store.ReadAsync());
        var id = Guid.NewGuid();
        var first = new ImportedItem("Пиво", 64000, 2, true);
        var second = new ImportedItem("Пицца", 85000, 1, false);
        ImportItemsRequest Import(params ImportedItem[] items) => new()
        {
            InstanceId = before.InstanceId, Revision = before.Revision, ImportId = id, Items = items,
        };

        await Assert.ThrowsAsync<ReceiptException>(() => database.Run(store =>
            store.ImportAsync(before.Id, Import(first, second with { Amount = -1 }), default)));
        Assert.Equal(before.Items.Length, (await database.Run(store => store.ReadAsync())).Items.Length);

        var request = Import(first, second);
        var saved = await database.Run(store => store.ImportAsync(before.Id, request, default));
        var repeated = await database.Run(store => store.ImportAsync(before.Id, request, default));
        Assert.Equal(before.Revision + 1, repeated.Revision);
        Assert.Equal(saved.Items.Select(item => item.Id), repeated.Items.Select(item => item.Id));
        Assert.Equal(new[] { "Пиво", "Пицца" }, repeated.Items.TakeLast(2).Select(item => item.Name));
        Assert.All(repeated.Items.TakeLast(2), item => Assert.Empty(repeated.Assignments[item.Id]));
        Assert.Equal(before.Result.Unassigned + 149000, repeated.Result.Unassigned);

        var weight = new ImportItemsRequest
        {
            InstanceId = repeated.InstanceId, Revision = repeated.Revision, ImportId = Guid.NewGuid(),
            Items = [new("Сыр", 12601, 1, true, .420m, "кг", 30000), new("Пробник", 0, 1, true)],
        };
        var badWeight = new ImportItemsRequest
        {
            InstanceId = weight.InstanceId, Revision = weight.Revision, ImportId = weight.ImportId,
            Items = [weight.Items![0]! with { Quantity = 2, Amount = 12600 }],
        };
        await Assert.ThrowsAsync<ReceiptException>(() => database.Run(store => store.ImportAsync(before.Id, badWeight, default)));
        await database.Run(store => store.ImportAsync(before.Id, weight, default));
        var loaded = await database.Run(store => store.ReadAsync());
        var cheese = loaded.Items[^2];
        Assert.Equal(.420m, cheese.PurchaseQuantity);
        Assert.Equal("кг", cheese.PurchaseUnit);
        Assert.Equal(30000, cheese.PurchaseUnitAmount);
        Assert.Equal(12601, cheese.Amount);
        Assert.True(cheese.ByPortion);
        Assert.Equal(1, cheese.Quantity);
        Assert.Equal(0, loaded.Items[^1].Amount);
        Assert.True(loaded.Items[^1].ByPortion);

        var selected = await database.Run(store => store.SelectAsync(cheese.Id, "anya", new SelectionRequest
        {
            InstanceId = loaded.InstanceId, Revision = loaded.Revision, Count = 1, Selected = true, AdminMode = true,
        }, receiptId: loaded.Id));
        Assert.Equal(12601, selected.Result.Totals["anya"]);
        Assert.Equal(new PersonalLine(cheese.Id, "Сыр", "1 порц.", 12601), Assert.Single(ReceiptCalculator.Lines(selected, "anya")));
    }
}
