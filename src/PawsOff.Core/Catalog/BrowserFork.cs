namespace PawsOff.Core.Catalog;

/// <param name="Family">Запись из families.json, откуда берутся правила.</param>
/// <param name="Places">Где браузер с таким устройством держит профили, в порядке вероятности.</param>
public sealed record Fork(string Family, IReadOnlyList<string> Places);

/// <summary>
/// Браузеры, которых нет в каталоге: Waterfox, LibreWolf, сборки Chromium. Узнаём по файлам движка рядом с exe, а место
/// профилей выводим так же, как сам движок.
/// shortcut: профиль в другом месте (--user-data-dir, абсолютный путь в profiles.ini, portable) не находим: страж
/// не смог бы проверить, что папка этого браузера. Переделать, если попросят.
/// </summary>
public static class BrowserFork
{
    public const string Chromium = "chromium-fork", Firefox = "firefox-fork";
    private const int LongestName = 40;

    // Лежат рядом с браузером, подписаны так же, а сами не браузеры.
    private static readonly string[] Helpers =
    [
        "private_browsing", "plugin-container", "updater", "pingsender", "default-browser-agent", "crashreporter", "crashhelper", "maintenanceservice",
        "helper", "chrome_proxy", "chrome_pwa_launcher", "notification_helper", "notification-helper", "nmhproxy", "elevation_service", "setup", "uninstall",
    ];

    /// <param name="read">Текст файла настроек; null, если его нет.</param>
    public static Fork? Look(string exe, ProfileEnvironment profile, IScanFileSystem files, Func<string, string?> read)
    {
        if (exe.LastIndexOf('\\') is not (> 2 and var slash) || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || Helpers.Contains(exe[(slash + 1)..^4], StringComparer.OrdinalIgnoreCase))
            return null;
        var folder = exe[..slash];
        try
        {
            if (IsFile(folder + @"\xul.dll") && read(folder + @"\application.ini") is { } ini)
                return FirefoxPlaces(ini, profile) is { Count: > 0 } places ? new(Firefox, places) : null;
            if (Roots(profile).FirstOrDefault(r => DataLocator.Contains(r, folder) && folder.Length > r.Length) is not { } root)
                return null;
            if (!IsFile(folder + @"\chrome.dll") && !files.GetNames(folder).Any(n => Version.TryParse(n, out _) && IsFile($@"{folder}\{n}\chrome.dll")))
                return null;
            const string application = @"\Application";
            var name = folder[(root.Length + 1)..];
            return name.EndsWith(application, StringComparison.OrdinalIgnoreCase) ? new(Chromium, [$@"{profile.LocalAppData}\{name[..^application.Length]}\User Data"]) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }

        bool IsFile(string path) => files.GetAttributes(path) is { } a && !a.HasFlag(FileAttributes.Directory) && !a.HasFlag(FileAttributes.ReparsePoint);
    }

    /// <summary>Тот же браузер, поставленный «для всех». Папку пользователя не добавляем: скрипты рядом с exe там подменит кто угодно.</summary>
    public static IReadOnlyList<string> SamePlaces(string exe, ProfileEnvironment profile) =>
        Roots(profile).FirstOrDefault(r => DataLocator.Contains(r, exe)) is { } root ? [.. Roots(profile).Select(r => r + exe[root.Length..]).Where(ExeMask.IsForAll)] : [];

    /// <summary>Профили этой папки принадлежат программе из каталога, и форк её себе не возьмёт.</summary>
    public static bool IsTaken(string place, IEnumerable<CatalogEntry> catalog, ProfileEnvironment profile) =>
        catalog.SelectMany(e => e.Data).Any(d => profile.Expand(d) is { } known && (DataLocator.Contains(known, place) || DataLocator.Contains(place, known)));

    /// <summary>Название из самого файла. Написать там можно что угодно, поэтому именем известной программы не назовёмся.</summary>
    public static string NameOf(string exe, string? product, IEnumerable<CatalogEntry> catalog)
    {
        var parts = exe.Split('\\');
        var name = new string([.. (product ?? "").Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '.' or '+')]).Trim();
        name = name.Length == 0 ? parts[^1][..^4] : name.Length > LongestName ? name[..LongestName].Trim() : name;
        if (!catalog.Any(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            return name;
        var folder = parts.SkipLast(1).LastOrDefault(p => !p.Equals("Application", StringComparison.OrdinalIgnoreCase));
        return $"{name} ({folder})";
    }

    private static string[] Roots(ProfileEnvironment profile) =>
        [.. new[] { profile.ProgramFiles, profile.ProgramFilesX86, profile.LocalAppData }.Where(r => r.Length > 0)];

    private static List<string> FirefoxPlaces(string ini, ProfileEnvironment profile)
    {
        string? Value(string name) => DataLocator.IniPath(ini, "App", name);
        var (own, vendor, app) = (Value("Profile"), Value("Vendor"), Value("Name"));
        // Место одно, и выбирает его сам движок: Profile, а без него Vendor и Name.
        var name = own ?? (app is null ? null : vendor is null ? app : vendor + "\\" + app);
        return name is null || name.Contains("..") || name.Contains(':') || name.StartsWith('\\') ? [] : [$@"{profile.AppData}\{name}\Profiles"];
    }
}
