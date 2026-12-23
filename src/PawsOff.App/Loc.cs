using System.Globalization;
using System.Resources;
using System.Windows.Markup;

namespace PawsOff.App;

/// <summary>Строки интерфейса из Resources/Strings*.resx.</summary>
public static class Loc
{
    public static ResourceManager Resources { get; } = new("PawsOff.App.Resources.Strings", typeof(Loc).Assembly);

    public static CultureInfo Culture { get; private set; } = CultureInfo.CurrentUICulture;

    /// <param name="language">"ru", "en" или "auto" — как в Windows.</param>
    public static void Use(string language) =>
        Culture = language is "ru" or "en" ? CultureInfo.GetCultureInfo(language) : CultureInfo.InstalledUICulture;

    public static string T(string key) => Resources.GetString(key, Culture) ?? key;

    public static string F(string key, params object?[] args) => string.Format(Culture, T(key), args);
}

/// <summary>{app:T Ключ} в разметке.</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TExtension(string key) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => Loc.T(key);
}
