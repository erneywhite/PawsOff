using System.Security;
using Microsoft.Win32;
using PawsOff.Core;
using PawsOff.Core.Catalog;
using PawsOff.Core.Safe;

namespace PawsOff.Protection;

/// <summary>Годится ли папка под сейф. Путь пришёл от окна, а создавать её будет SYSTEM.</summary>
internal static class SafePlace
{
    /// <param name="profile">Папка профиля владельца.</param>
    /// <param name="taken">Папки под охраной: сейф не должен ни лежать в них, ни накрывать их.</param>
    /// <param name="clouds">Папки, которые синхронизирует облако.</param>
    public static string? Problem(string profile, string place, IEnumerable<string> taken, IEnumerable<string> clouds)
    {
        if (!UserProfiles.MayHold(profile, place) || Path.GetPathRoot(place) is not { Length: 3 } root || root.Length == place.Length)
            return SafeProblem.BadPlace;
        // Папку выше или саму папку системы человек мог выбрать по ошибке.
        if (Reserved.Any(r => Crosses(r, place)) || taken.Any(t => Crosses(t, place)) || DataLocator.Contains(place, profile))
            return SafeProblem.BadPlace;
        if (clouds.Any(c => DataLocator.Contains(c, place)))
            return SafeProblem.Cloud;
        return new DriveInfo(root) is { DriveType: DriveType.Fixed, IsReady: true, DriveFormat: "NTFS" } ? null : GuardProblem.BadDisk;
    }

    /// <summary>Где в профиле появится папка сейфа.</summary>
    public static string? View(string profile, string name) => SafeNames.IsAllowed(name) ? Path.Combine(profile, name) : null;

    private static readonly string[] Reserved = [.. new[]
    {
        Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.CommonApplicationData,
    }.Select(Environment.GetFolderPath).Where(f => f.Length > 0)];

    private static bool Crosses(string a, string b) => DataLocator.Contains(a, b) || DataLocator.Contains(b, a);

    /// <summary>Папки OneDrive, Dropbox и других, кто сообщил о них Windows. MEGA и подобные сюда не попадают.</summary>
    public static IReadOnlyList<string> Clouds()
    {
        const string path = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager";
        var found = new List<string>();
        try
        {
            using var manager = Registry.LocalMachine.OpenSubKey(path);
            foreach (var provider in manager?.GetSubKeyNames() ?? [])
            {
                using var roots = manager!.OpenSubKey(provider + @"\UserSyncRoots");
                found.AddRange((roots?.GetValueNames() ?? []).Select(n => roots!.GetValue(n) as string).Where(v => !string.IsNullOrEmpty(v)).Select(v => Path.TrimEndingDirectorySeparator(v!)));
            }
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            // Без подсказки обойдёмся: это предупреждение, а не защита.
        }

        return found;
    }
}
