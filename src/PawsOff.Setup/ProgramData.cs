using System.ComponentModel;
using System.Runtime.InteropServices;

namespace PawsOff.Setup;

/// <summary>
/// Папки, открытые только SYSTEM: журнал, настройки и данные программ, которые страж ещё не вернул. Администратору туда можно
/// с правами резервного копирования, менять ради этого права на сами файлы незачем.
/// </summary>
public sealed class ProgramData(string common, IReadOnlyList<string> disks)
{
    private const string Vaults = "vaults", OtherVaults = "PawsOffVaults";
    private readonly string _data = Path.Combine(common, "PawsOff");

    public string Folder => _data;

    public static ProgramData OfThisComputer() => new(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        [.. DriveInfo.GetDrives().Where(d => d is { DriveType: DriveType.Fixed, IsReady: true }).Select(d => d.Name)]);

    /// <summary>Папки программ, которые так и лежат в хранилище. Стирать их нельзя никогда: это данные человека.</summary>
    public IReadOnlyList<string> Kept()
    {
        BackupRights.Enable();
        return [.. disks.Select(d => Path.Combine(d, OtherVaults)).Prepend(Path.Combine(_data, Vaults)).Where(Directory.Exists)
            .SelectMany(Directory.GetDirectories).Where(d => Directory.EnumerateFileSystemEntries(d).Any())];
    }

    /// <param name="safe">Где лежит сейф, который оставили зашифрованным; null, если его нет или где он, неизвестно.</param>
    /// <returns>Чего стирать не стал.</returns>
    public IReadOnlyList<string> Erase(string? safe)
    {
        var kept = Kept();
        var spared = new List<string>(kept);
        if (Directory.Exists(_data))
        {
            // Диск с сейфом могли отключить, и тогда ключ, завёрнутый фразой восстановления, есть только у нас. Не видим его
            // рядом с сейфом, свой не стираем. Если сейфа нет, нет и папки с ключом.
            var alone = safe is null || !File.Exists(Path.Combine(safe, "masterkey.cryptomator"));
            foreach (var entry in new DirectoryInfo(_data).GetFileSystemInfos())
            {
                if (entry.Name.Equals(Vaults, StringComparison.OrdinalIgnoreCase) && kept.Count > 0)
                    continue;
                if (alone && entry.Name.StartsWith("safe", StringComparison.OrdinalIgnoreCase))
                {
                    spared.Add(entry.FullName);
                    continue;
                }

                if (entry is DirectoryInfo)
                    ProgramFolder.Remove(entry.FullName);
                else
                    entry.Delete();
            }

            if (spared.Count == 0)
                Directory.Delete(_data);
        }

        foreach (var empty in disks.Select(d => Path.Combine(d, OtherVaults)).Where(Directory.Exists))
        {
            if (!kept.Any(k => k.StartsWith(empty + '\\', StringComparison.OrdinalIgnoreCase)))
                ProgramFolder.Remove(empty);
        }

        return spared;
    }

    /// <summary>Точки, куда подключались тома. После остановки стража за ними ничего нет.</summary>
    public void EraseMounts()
    {
        BackupRights.Enable();
        ProgramFolder.Remove(_data + "Mnt");
    }
}

/// <summary>Читать и удалять, не глядя на права. Есть у администратора, но до просьбы выключены.</summary>
internal static class BackupRights
{
    public static void Enable()
    {
        if (!OpenProcessToken(GetCurrentProcess(), 0x28, out var token))
            throw new Win32Exception();
        try
        {
            foreach (var name in new[] { "SeBackupPrivilege", "SeRestorePrivilege" })
            {
                var one = new Privilege { Count = 1, Attributes = 2 };
                // Без прав администратора их нет вовсе. Тогда чужое просто не откроется.
                if (!LookupPrivilegeValue(null, name, out one.Id) || !AdjustTokenPrivileges(token, false, ref one, 0, IntPtr.Zero, IntPtr.Zero))
                    throw new Win32Exception();
            }
        }
        finally
        {
            CloseHandle(token);
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct Privilege
    {
        public int Count;
        public long Id;
        public int Attributes;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", EntryPoint = "LookupPrivilegeValueW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValue(string? system, string name, out long id);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, [MarshalAs(UnmanagedType.Bool)] bool disableAll, ref Privilege state, int size, IntPtr old, IntPtr oldSize);
}
