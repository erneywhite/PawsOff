using PawsOff.Core;
using PawsOff.Core.Safe;

namespace PawsOff.App;

/// <summary>Где на дисках лежат зашифрованные файлы сейфа.</summary>
public static class SafeFolders
{
    public static bool IsSafe(string folder) => File.Exists(Path.Combine(folder, SafeKey.FileName)) && File.Exists(Path.Combine(folder, SafeKey.ConfigName));

    /// <summary>
    /// Куда положить новый сейф, если человек показал эту папку. Пустую берём как есть, в остальных делаем свою:
    /// корень диска или «Документы» целиком под сейф никто не отдаст.
    /// </summary>
    public static string PlaceIn(string folder, string name) =>
        Path.GetPathRoot(folder) != folder && IsEmpty(folder) ? folder : Free(Path.Combine(folder, name));

    /// <summary>Такое же имя, но ещё не занятое.</summary>
    public static string Free(string path)
    {
        var free = path;
        for (var i = 2; Directory.Exists(free) || File.Exists(free); i++)
            free = $"{path} {i}";
        return free;
    }

    /// <summary>Человек мог показать и сам сейф, и папку, в которой он лежит. null, если сейфа тут нет.</summary>
    public static string? SafeIn(string folder) => Look(folder, IsSafe);
    private static string? Look(string folder, Func<string, bool> fits) => fits(folder) ? folder : Children(folder).FirstOrDefault(fits);

    /// <summary>Сейф от прошлой установки: в корне дисков и там, куда его кладут чаще всего.
    /// Чужие хранилища Cryptomator сами не предлагаем: после приёма писать в них смог бы только Pawsoff.</summary>
    public static string? FindOld(IEnumerable<string> roots) =>
        roots.Select(r => Look(r, f => IsSafe(f) && File.Exists(Path.Combine(f, SafeInfo.ReadMe)))).FirstOrDefault(f => f is not null);

    public static IEnumerable<string> UsualRoots(string profile) =>
    [
        profile,
        .. new[] { Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.DesktopDirectory }.Select(Environment.GetFolderPath).Where(f => f.Length > 0),
        .. DriveInfo.GetDrives().Where(d => d is { DriveType: DriveType.Fixed, IsReady: true }).Select(d => d.RootDirectory.FullName),
    ];

    private static bool IsEmpty(string folder)
    {
        try
        {
            return !Directory.EnumerateFileSystemEntries(folder).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static IReadOnlyList<string> Children(string folder)
    {
        try
        {
            return Directory.GetDirectories(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
