using System.Globalization;
using System.Text.RegularExpressions;

namespace GeneralExpenses.Api;

// Правила описывают реквизиты логической строки. Их роль уточняют колонки и контекст.
internal static class RussianReceiptPatterns
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static Regex Create(string pattern) => new(pattern, Options, TimeSpan.FromMilliseconds(100));
    private const string Space = @"[ \t\u00A0\u202F]";
    private const string Number = @"(?:[0-9]{1,3}(?:[ \u00A0\u202F][0-9]{3}){1,2}|[0-9]{1,9})(?:[.,][0-9]{2})?";
    private const string Currency = @"(?:₽|руб\.?|р\.?|RUB)";
    private const string Quantity = @"[0-9]{1,9}(?:[.,][0-9]{1,6})?";
    private const string Unit = @"(?:шт\.?|кг\.?|г\.?|л\.?|мл\.?|мг\.?|т\.?|м\.?|см\.?|упак\.?|уп\.?|ед\.?|порц(?:ия|ии|ий)?\.?)";
    private const string Multiply = @"[xх×*]";
    private const string MoneyToken = @"[-−+]?" + Number;
    private const string TotalWords = @"(?:итого?(?:\s+к\s+оплате)?|к\s+оплате|сумма\s+расч[её]та|общая\s+сумма|всего(?:\s+к\s+оплате)?|total|amount\s+due)";

    internal static readonly Regex Money = Create(@"^\s*=?\s*(?<value>" + MoneyToken + @")\s*(?:" + Currency + @")?\s*$");
    internal static readonly Regex QuantityOnly = Create(@"^\s*(?<quantity>" + Quantity + @")\s*(?<unit>" + Unit + @")?\s*$");
    internal static readonly Regex GrandTotal = Create(@"^\s*" + TotalWords + @"\s*[:=]?\s*(?:(?<amount>" + Number + @")\s*(?:" + Currency + @")?)?\s*$");
    internal static readonly Regex Subtotal = Create(@"^\s*(?:подытог|сумма\s+заказов|промежуточный\s+итог|итого?\s+по\s+предприятиям|(?:сумма|итого?)\s+по\s+(?:ип|[о0]{3}|а[о0])\b|(?:сумма|итого?)\s+без\s+скидки)(?=$|[\s:=])");
    internal static readonly Regex Discount = Create(@"^\s*(?:общая\s+скидка|(?:скидка|наценка|надбавка)(?:\s+на\s+(?:чек|товар|позицию))?|сумма\s+(?:скидки|наценки|надбавки))(?=$|\s*[:=]|\s+[-−+0-9])");
    internal static readonly Regex Surcharge = Create(@"^\s*(?:сумма\s+)?(?:наценк|надбавк)");
    internal static readonly Regex Payment = Create(@"^\s*(?:наличными|безналичными|безнал(?:ичная\s+оплата)?|электронными|оплата\s+(?:картой|наличными|безналичными|по\s+сбп)|сдача|аванс|предоплата|постоплата|встречное\s+предоставление)(?=$|\s*[:=]|\s+[0-9])");
    internal static readonly Regex Vat = Create(@"^\s*(?:(?:сумма\s+)?ндс(?:\s*\d+(?:[.,]\d+)?\s*%|\s+не\s+облагается)?|без\s+ндс)(?=$|[\s:=])");
    internal static readonly Regex FiscalId = Create(@"^\s*(?:инн(?:\s+(?:поставщика|продавца))?|(?:рн|зн)\s*ккт|ккт|фн|фд|фпд?|офд|ффд|сно)\s*(?:[:№#=]|\s|$)");
    internal static readonly Regex FiscalHeader = Create(@"^\s*(?:кассовый\s+чек|бланк\s+строгой\s+отч[её]тности)(?=$|[\s/:№#])");
    internal static readonly Regex GuestBill = Create(@"^\s*(?:гостевой\s+сч[её]т|пре[- ]?чек|предварительный\s+сч[её]т|сч[её]т\s+на\s+оплату)(?=$|[\s:№#])");
    internal static readonly Regex NonPurchase = Create(@"^\s*(?:(?:(?:кассовый\s+)?чек\s*[/:-]?\s*)?(?:возврат\s+(?:прихода|расхода)|расход)|(?:кассовый\s+)?чек\s+коррекции|признак\s+расч[её]та\s*:\s*(?:возврат|расход))(?=$|[\s:/])");
    internal static readonly Regex HeaderField = Create(@"^\s*(?:кассир|официант|стол(?:ик)?|заказ|смена|чек|дата|время|место\s+расч[её]тов|адрес)\s*(?:[:№#]|\s+[0-9])");
    internal static readonly Regex GuestBillField = Create(@"^\s*(?:(?:[сcоo]ч[еёe]т\s*(?:№|#|n(?:o)?\.?|[ьb]))\s*[0-9]+|сч[её]т\s+(?:открыт|закрыт)|дата\s+печати|место\s+стол|сотрудник)(?=$|[\s:])");
    internal static readonly Regex ColumnQuantity = Create(@"^\s*(?:кол(?:[.\s-]*во)?\.?|количество|qty)\s*$");
    internal static readonly Regex ColumnPrice = Create(@"^\s*(?:цена(?:\s+(?:без\s+скидки|за\s+(?:ед\.?|шт\.?|единицу)))?|price)\s*$");
    internal static readonly Regex ColumnAmount = Create(@"^\s*(?:сумма|стоимость|amount)\s*$");
    internal static readonly Regex ColumnName = Create(@"^\s*(?:наименование|название|блюдо|товар|позиция|предмет\s+расч[её]та|item|description)\s*$");
    internal static readonly Regex RetailAmount = Create(@"^(?:итого?|сумма(?:\s+со\s+скидкой)?|стоимость|amount)$");
    internal static readonly Regex RetailDiscount = Create(@"^(?:скидка|скидка\s+на\s+товар|discount)(?:\s*,?\s*%)?$");
    internal static readonly Regex RetailNetPrice = Create(@"^(?:(?:цена\s+)?(?:со|с)\s+скидкой|цена\s+после\s+скидки)$");
    internal static readonly Regex RetailPricePrefix = Create(@"^цена\s+(?:со|с|после)$");
    internal static readonly Regex RetailVat = Create(@"^(?:[нh][дdаa][сc]|vat)$");
    internal static readonly Regex RetailSku = Create(@"^(?<code>[0-9]{3,14})\s+(?<name>.*\p{L}.*)$");
    internal static readonly Regex RetailWeight = Create(@"(?<![\p{L}\p{N}.,])1\s*(?<unit>кг|г|л)\.?$");
    internal static readonly Regex SummaryField = Create(@"(?<![\p{L}\p{N}])(?<label>" + TotalWords +
        @"|подытог|сумма\s+заказов|промежуточный\s+итог|округление|(?:общая\s+)?скидка(?:\s+на\s+(?:чек|товар|позицию))?" +
        @"|(?:наценка|надбавка)(?:\s+на\s+(?:чек|товар|позицию))?|сумма\s+(?:скидки|наценки|надбавки)" +
        @"|наличными|безналичными|электронными|безнал|сдача|оплата\s+(?:картой|наличными|безналичными|по\s+сбп)" +
        @"|(?:[а-яa-z]\s*:\s*)?(?:сумма\s+)?ндс(?:\s+[0-9]+(?:[.,][0-9]+)?\s*%)?" +
        @"|касса|кассир|смена|чек|инн|сно|покупатель)(?=\s*[:=]|\s+(?:[-−+]?\s*[0-9]|[OoОо][.,])|\s*$)");
    internal static readonly Regex Rounding = Create(@"^округление$");
    internal static readonly Regex OverallDiscount = Create(@"^(?:общая\s+скидка|скидка\s+на\s+чек)$");
    internal static readonly Regex EndOfFiscalSummary = Create(@"^(?:пользователь|покупатель|сайт\s+фнс|касса|кассир|адрес)\s*:");
    internal static readonly Regex Marking = Create(@"^\s*\[\s*[мmч4][+\-з3]?\s*\](?:\s*[0-9]{1,8})?\s*$");
    internal static readonly Regex Separator = Create(@"^\s*[-_=–—*]{3,}\s*$");

    // Explicit arithmetic row, both quantity and unit-price interpretations must be checked.
    // Do not infer direction from the multiplication sign alone.
    internal static readonly Regex Multiplication = Create(@"^\s*(?<left>" + Quantity + @")\s*(?<leftUnit>" + Unit + @")?\s*" + Multiply + @"\s*(?<right>" + Quantity + @")\s*(?<rightUnit>" + Unit + @")?(?:\s*(?:=|:)\s*(?<amount>" + Number + @")\s*(?:" + Currency + @")?)?\s*$");
    // Conservative inline candidate: whole-ruble prices without currency need geometry/context.
    internal static readonly Regex InlineAmount = Create(@"^\s*(?<name>.*?\p{L}.*?)" + Space + @"+(?:=\s*)?(?<amount>(?:[0-9]{1,3}(?:[ \u00A0\u202F][0-9]{3}){1,2}|[0-9]{1,9})[.,][0-9]{2}|[0-9]{1,9}(?=\s*" + Currency + @"\s*$))\s*(?:" + Currency + @")?\s*$");
    internal static readonly Regex SummaryHeading = Create(@"^\s*итого?\s+по\s+предприятиям\b");
    internal static readonly Regex Seller = Create(@"^\s*(?:ип|[о0]{3}|а[о0]|пао|поставщик|продавец)(?=$|[\s:])");
    internal static readonly Regex SellerSubtotal = Create(@"^\s*(?:сумма|итого?)\s+по\s+(?:ип|[о0]{3}|а[о0])\b");
    internal static readonly Regex AmountDue = Create(@"^\s*(?:итого?\s+к\s+оплате|к\s+оплате|общая\s+сумма|всего\s+к\s+оплате|amount\s+due)\b");
    internal static readonly Regex FiscalDetails = Create(@"^\s*(?:сайт\s+фнс|сно|кассир|официант|касса|телефон|км|код\s+(?:маркировки|товара)|штрихкод|штрих-код|серийный\s+номер|проверка\s+маркировки|(?:безналичные\s+)?чаевые|спасибо|(?:https?://|www\.)|[0-9]{12,})");
    internal static readonly Regex DateOrTime = Create(@"^\s*(?:\d{1,2}[./-]\d{1,2}[./-]\d{2,4}|\d{4}-\d{2}-\d{2}|\d{1,2}:\d{2})(?:$|\s)");
    internal static readonly Regex MarkingPrefix = Create(@"^\s*\[\s*[мmч4][+\-з3]?\s*\]\s*");
    internal static readonly Regex QuantityField = Create(@"^\s*(?:кол(?:[.\s-]*во)?\.?|количество|qty)\s*:\s*(?<value>.+)$");
    internal static readonly Regex UnitField = Create(@"^\s*(?:ед\.?\s*изм\.?|единица\s+измерения|мера\s+количества)\s*:\s*(?<value>" + Unit + @")\s*$");
    internal static readonly Regex PriceField = Create(@"^\s*(?:цена(?:\s+за\s+(?:ед\.?|шт\.?|единицу))?|price)\s*:\s*(?<value>.+)$");
    internal static readonly Regex AmountField = Create(@"^\s*(?:(?:сумма|стоимость)(?:\s+позиции)?\s*:|=)\s*(?<value>.+)$");
    internal static readonly Regex ItemAdjustment = Create(@"\bна\s+(?:товар|позицию)\b");
    internal static readonly Regex InlineEquation = Create(@"^(?<name>.+?\p{L}.*?)\s+(?<equation>" + Quantity +
        @"(?:\s*" + Unit + @")?\s*" + Multiply + @".+)$");
    internal static readonly Regex InlineColumns = Create(@"^(?<name>.+?\p{L}.*?)\s+(?<quantity>" + Quantity +
        @"(?:\s*" + Unit + @")?)\s+(?<price>" + Number + @")\s+(?<amount>" + Number + @")(?:\s*" + Currency + @")?$");
    internal static readonly Regex MarkingPayload = Create(@"^\s*(?:\(01\)|01)\d{14}(?:\(21\)|21)\S{4,}\s*$");

    // Zero and negatives are syntactically valid; allow them only in appropriate business contexts.
    internal static bool TryReadMoney(string text, out long kopecks)
    {
        kopecks = 0;
        var match = Money.Match(text);
        if (!match.Success) return false;
        var value = match.Groups["value"].Value.Replace(" ", "").Replace("\u00A0", "")
            .Replace("\u202F", "").Replace(',', '.').Replace('−', '-');
        if (!decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var amount)) return false;
        // Application guard; not a legal limit.
        if (Math.Abs(amount) > 100_000_000m) return false;
        kopecks = (long)(amount * 100m);
        return true;
    }
}
