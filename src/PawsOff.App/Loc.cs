using System.Globalization;
using System.Resources;
using System.Windows.Markup;

namespace PawsOff.App;

/// <summary>Строки интерфейса из Resources/Strings*.resx.</summary>
public static class Loc
{
    public static ResourceManager Resources { get; } = new("PawsOff.App.Resources.Strings", typeof(Loc).Assembly);

    public static CultureInfo Culture { get; private set; } = CultureInfo.CurrentUICulture;

    /// <summary>Язык, на котором человек видит Windows. Сменить его можно только новым входом, и окно тогда запускается заново.</summary>
    public static CultureInfo Windows { get; } = CultureInfo.CurrentUICulture;

    public static bool IsWindowsRussian => Windows.TwoLetterISOLanguageName == "ru";

    /// <summary>То, что видно в Проводнике, а не в наших окнах: на языке Windows, что бы ни стояло в настройках.</summary>
    public static string Shell(string key) => Resources.GetString(key, Windows) ?? key;

    /// <param name="language">"ru", "en" или "auto" — как в Windows.</param>
    public static void Use(string language) =>
        Culture = language is "ru" or "en" ? CultureInfo.GetCultureInfo(language) : Windows;

    public static string T(string key) => Resources.GetString(key, Culture) ?? key;

    public static string F(string key, params object?[] args) => string.Format(Culture, T(key), args);

    /// <summary>Строка с числом: ключи на _1, _2 и _5 для «1 раз», «2 раза», «5 раз».</summary>
    public static string N(string key, int number)
    {
        var (tens, ones) = (number % 100, number % 10);
        var form = Culture.TwoLetterISOLanguageName != "ru" ? number == 1 ? "_1" : "_5"
            : tens is >= 11 and <= 14 ? "_5" : ones == 1 ? "_1" : ones is >= 2 and <= 4 ? "_2" : "_5";
        return F(key + form, number);
    }
}

/// <summary>{app:T Ключ} в разметке.</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TExtension(string key) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => Loc.T(key);
}
