using System.Diagnostics;
using Microsoft.Win32;
using PawsOff.Core;
using PawsOff.Core.Catalog;
using PawsOff.Protection;

namespace PawsOff.Service;

/// <summary>Поиск программ для вошедшего пользователя: сама служба работает от SYSTEM, и её профиль не тот.</summary>
public static class UserScan
{
    /// <summary>Чьи данные лежат в папке. Чужой профиль не трогаем: окно работает от имени человека, а служба видит всех.</summary>
    public static CatalogEntry? Recognize(string sid, string path)
    {
        if (ProfileFolder(sid) is not { } own || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) || Path.GetFullPath(path) != path)
            return null;
        var profiles = Path.GetDirectoryName(own)!;
        if (DataLocator.Contains(profiles, path) && !DataLocator.Contains(own, path) && !DataLocator.Contains(Path.Combine(profiles, "Public"), path))
            return null;
        return new DiskSearch(new PhysicalFileSystem(), ProgramCatalog.Load()).Recognize(path);
    }

    // Список профилей меняет только администратор, а переменные окружения пользователя кто угодно.
    private static string? ProfileFolder(string sid) => Registry.GetValue(
        $@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{sid}", "ProfileImagePath", null) as string;

    public static ScanResult Run(string sid, VaultMap? vaults, Action<string> log)
    {
        if (ProfileFolder(sid) is not { } folder)
            return new([], []);
        var clock = Stopwatch.StartNew();
        var profile = ProfileEnvironment.For(folder);
        var result = new ProgramScanner(new PhysicalFileSystem(), profile, new WindowsSources(sid, profile, vaults is null ? null : vaults.RealPath), vaults?.Places)
            .Scan(ProgramCatalog.Load(), ProgramCatalog.LoadHarmless());
        log($"поиск программ: нашёл {result.Found.Count}, остальных {result.Others.Count}, {clock.ElapsedMilliseconds} мс");
        return result;
    }
}
