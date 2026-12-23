using System.Text.RegularExpressions;

namespace PawsOff.Core;

/// <summary>Замазывает имя пользователя и компьютера в отчёте, который человек будет кому-то слать.</summary>
public static partial class Redactor
{
    public const string Mask = "***";

    [GeneratedRegex("""(?<=[\\/](?:Users|Documents and Settings)[\\/])(?!(?:Public|Default|All Users)(?:[\\/]|$))[^\\/"<>|:*?\r\n]+""",
        RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex ProfileFolder();

    public static string Redact(string text, params string[] names)
    {
        var result = ProfileFolder().Replace(text, Mask);
        foreach (var name in names)
        {
            // Однобуквенные имена вырезали бы пол-отчёта; их уже закрывает замена папки профиля.
            if (name.Length < 2)
                continue;
            result = Regex.Replace(
                result,
                $@"(?<![\p{{L}}\p{{Nd}}]){Regex.Escape(name)}(?![\p{{L}}\p{{Nd}}])",
                Mask,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        return result;
    }
}
