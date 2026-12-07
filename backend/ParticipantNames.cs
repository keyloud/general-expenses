using System.Text;
using System.Text.RegularExpressions;

namespace GeneralExpenses.Api;

internal static class ParticipantNames
{
    public const string Duplicate = "Участник с таким именем уже есть. Укажите другое имя";
    public const string DuplicateCode = "PARTICIPANT_NAME_ALREADY_EXISTS";

    public static string Key(string value) => Regex.Replace(value.Normalize(NormalizationForm.FormC), @"\s+", " ").Trim();

    public static bool Exists(IEnumerable<string> names, string name) =>
        names.Any(existing => string.Equals(Key(existing), name, StringComparison.OrdinalIgnoreCase));

    public static string? Normalize(string? value)
    {
        if (value is null || value.Any(char.IsControl)) return null;
        var name = Key(value);
        return name.Length is > 0 and <= 100 ? name : null;
    }

    public static string Resolve(string? entered, string? fallback)
    {
        if (entered?.Any(char.IsControl) == true)
            throw new ReceiptException(400, "Имя не должно содержать управляющие символы.");
        return Normalize(string.IsNullOrWhiteSpace(entered) ? fallback : entered)
            ?? throw new ReceiptException(400, "Укажите имя длиной от 1 до 100 символов.");
    }
}
