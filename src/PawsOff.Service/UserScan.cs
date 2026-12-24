using System.Diagnostics;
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
        if (UserProfiles.Folder(sid) is not { } own || !UserProfiles.MayHold(own, path))
            return null;
        return new DiskSearch(new PhysicalFileSystem(), ProgramCatalog.Load()).Recognize(path);
    }

    public static ScanResult Run(string sid, VaultMap? vaults, Action<string> log)
    {
        if (UserProfiles.Folder(sid) is not { } folder)
            return new([], []);
        var clock = Stopwatch.StartNew();
        var profile = ProfileEnvironment.For(folder);
        var result = new ProgramScanner(new HidingFileSystem(new PhysicalFileSystem(), vaults?.Decoys ?? []), profile, new WindowsSources(sid, profile, vaults is null ? null : vaults.RealPath), vaults?.Places)
            .Scan(ProgramCatalog.Load(), ProgramCatalog.LoadHarmless());
        log($"поиск программ: нашёл {result.Found.Count}, остальных {result.Others.Count}, {clock.ElapsedMilliseconds} мс");
        return result;
    }
}
