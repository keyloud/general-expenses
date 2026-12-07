namespace GeneralExpenses.Api;

public enum ReceiptCategory
{
    Other = 0, Restaurant = 1, Retail = 2, Bar = 3, Travel = 4, HomeAndRepair = 5, Entertainment = 6
}

public enum ReceiptCategorySource { Automatic = 0, Manual = 1 }

public static class ReceiptCategories
{
    private static readonly string[] Universal = ["Вместе лучше. Поровну проще.", "Каждому своё. Всем удобно.",
        "Делим счёт, а не дружбу.", "Общий счёт. Личный комфорт.", "Без споров. Без калькулятора. Поровну."];

    private static readonly (string Emoji, string[] Phrases)[] Themes =
    [
        ("🧾", []),
        ("🍽️", ["Вместе вкуснее. Поровну проще.", "Хороший вечер. Честный счёт.", "Больше вкуса. Меньше расчётов."]),
        ("🛒", ["Общие покупки. Честный расчёт.", "Купили вместе. Посчитали поровну.", "Покупки общие — расходы понятные."]),
        ("🍻", ["Хороший вечер. Честный счёт.", Universal[2], "Больше общения. Меньше расчётов."]),
        ("✈️", ["Делите расходы, умножайте впечатления.", "Больше приключений. Меньше расчётов.", "Вместе путешествовать проще."]),
        ("🛠️", ["Общее дело. Честные расходы.", "Строим вместе. Считаем поровну.", "Большие планы. Понятные расходы."]),
        ("🎉", ["Больше праздника. Меньше расчётов.", "Впечатления общие. Расходы понятные.", "Хорошие моменты — вместе."])
    ];

    private static readonly string[] Legacy = [Themes[1].Phrases[0], Themes[1].Phrases[1], Universal[1], Universal[2],
        "Собрались вместе — рассчитались честно.", Universal[4], "Ваш вечер — наши расчёты.", Universal[3],
        "Распределили быстро. Отдохнули спокойно.", "Чек один — решения у каждого свои."];

    public static ReceiptCategory FromModel(string? value) => value switch
    {
        "restaurant" => ReceiptCategory.Restaurant, "retail" => ReceiptCategory.Retail,
        "bar" => ReceiptCategory.Bar, "travel" => ReceiptCategory.Travel,
        "home_and_repair" => ReceiptCategory.HomeAndRepair, "entertainment" => ReceiptCategory.Entertainment,
        _ => ReceiptCategory.Other
    };

    public static string Emoji(ReceiptCategory? category) => Themes[(int)(category ?? ReceiptCategory.Other)].Emoji;

    public static string Phrase(string id, ReceiptCategory? category)
    {
        var choices = Themes[(int)(category ?? ReceiptCategory.Other)].Phrases;
        var index = (int)(Hash(id) % (choices.Length + Universal.Length));
        return index < choices.Length ? choices[index] : Universal[index - choices.Length];
    }

    public static string LegacyPhrase(string id) => id == "demo" ? Legacy[0] : Legacy[Hash(id) % Legacy.Length];

    private static uint Hash(string id)
    {
        uint hash = 2166136261;
        foreach (var character in id) hash = unchecked((hash ^ character) * 16777619);
        return hash;
    }
}
