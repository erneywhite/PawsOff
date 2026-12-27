using Microsoft.Win32;
using PawsOff.Core;
using PawsOff.Core.Catalog;

namespace PawsOff.Protection;

/// <summary>
/// Данные программ, о которых настройки охраны не знают: файл настроек испорчен вместе с копией. Ссылка на месте папки
/// ведёт на точку тома с именем хранилища, по ней и узнаём, куда данные вернуть. Нужно только аварийному выходу и удалению.
/// </summary>
public static class LostVaults
{
    /// <param name="data">Папка данных Pawsoff.</param>
    /// <param name="known">О чём уже сказали: данные этих папок лежат там не потерянными.</param>
    public static IReadOnlyList<RecoveryProblem> Return(string data, string mounts, IReadOnlyList<RecoveryProblem> known)
    {
        var stores = DriveInfo.GetDrives().Where(d => d is { DriveType: DriveType.Fixed, IsReady: true }).Select(d => Path.Combine(d.Name, VaultTake.OtherDrives))
            .Prepend(Path.Combine(data, "vaults"));
        return Return(stores, mounts, UsualPlaces, known);
    }

    internal static IReadOnlyList<RecoveryProblem> Return(IEnumerable<string> stores, string mounts, Func<IReadOnlyList<string>> usual, IReadOnlyList<RecoveryProblem> known)
    {
        var problems = new List<RecoveryProblem>();
        IReadOnlyList<string>? places = null;
        foreach (var store in stores.Where(Directory.Exists))
        {
            foreach (var real in Directory.GetDirectories(store))
            {
                if (!Directory.EnumerateFileSystemEntries(real).Any() || known.Any(k => k.Place.StartsWith(real, StringComparison.OrdinalIgnoreCase)))
                    continue;
                var mount = Path.Combine(mounts, Path.GetFileName(real));
                places ??= usual();
                // Рядом «имя-2»: какая из двух папок настоящая, отсюда не понять.
                var twin = Directory.Exists(real + "-2");
                var view = twin ? null : places.FirstOrDefault(p => string.Equals(SystemFolders.LinkTarget(p), mount, StringComparison.OrdinalIgnoreCase));
                if (view is null)
                    problems.Add(new(RecoveryTrouble.Unplaced, real));
                else if (VaultRestore.Run(real, view, mount, wasTaken: true) is { } problem)
                    problems.Add(problem);
            }
        }

        return problems;
    }

    private static IReadOnlyList<string> UsualPlaces()
    {
        using var list = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
        var catalog = ProgramCatalog.LoadAll();
        return [.. (list?.GetSubKeyNames() ?? []).Select(UserProfiles.Folder).OfType<string>().Select(ProfileEnvironment.For)
            .SelectMany(profile => catalog.SelectMany(e => e.Data).Select(profile.Expand)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)];
    }
}
