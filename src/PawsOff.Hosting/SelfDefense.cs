using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;

namespace PawsOff.Hosting;

/// <summary>
/// Не даёт администратору убрать сторожа в обход PIN: остановить или перенастроить службу, подменить
/// файлы программы. Включается, только когда есть ключ восстановления, иначе программу было бы нечем
/// снять. На время выключения по PIN всё открыто: так ставятся обновления.
/// shortcut: администратор всё ещё может убить процесс или забрать права через SeTakeOwnership и
/// SeRestore, полностью это закрывает только драйвер или PPL. Убитую службу Windows поднимает сама.
/// </summary>
public sealed class SelfDefense(string service, string programFolder) : IDisposable
{
    // SYSTEM нужен полный доступ явно: обычно он получает его как администратор.
    private const string SystemFull = "(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;SY)";
    private const string Others = "(A;;CCLCSWLOCRRC;;;IU)(A;;CCLCSWLOCRRC;;;SU)";
    private const string LockedService = "D:" + SystemFull + "(A;;CCLCSWRPLOCRRC;;;BA)" + Others;
    private const string OpenService = "D:" + SystemFull + "(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)" + Others;

    // OW ограничивает владельца файла: иначе администратор, который их ставил, вернул бы себе права.
    private const string LockedFolder = "D:P(A;OICI;FA;;;SY)(A;OICI;0x1200a9;;;BA)(A;OICI;0x1200a9;;;BU)(A;OICI;0x1200a9;;;OW)";
    private const string OpenFolder = "D:";

    private readonly Lock _gate = new();
    private readonly Dictionary<string, FileStream> _held = [];
    private bool? _applied;
    private volatile bool _locked;

    public Action<string> Log { get; set; } = _ => { };
    public Action? LockedChanged { get; set; }

    /// <summary>Решает сразу, права на диске догоняют в <see cref="Apply"/>.</summary>
    public bool Locked
    {
        get => _locked;
        set
        {
            if (_locked == value)
                return;
            _locked = value;
            LockedChanged?.Invoke();
        }
    }

    public void Apply()
    {
        lock (_gate)
        {
            var locked = _locked;
            if (_applied == locked)
                return;
            var ok = Try("права на службу", () => ServiceRecovery.SetAccess(service, locked ? LockedService : OpenService));
            ok &= Try("права на папку программы", () => SetFolder(locked ? LockedFolder : OpenFolder));
            _applied = ok ? locked : null;
            if (ok)
                Log(locked ? "самозащита включена" : "самозащита снята");
        }
    }

    /// <summary>Пока файл открыт, его не удалить и не подменить даже с правом восстановления.</summary>
    public void Hold(IEnumerable<string> files)
    {
        lock (_gate)
        {
            foreach (var path in files)
            {
                if (!_held.ContainsKey(path) && File.Exists(path))
                    Try("удержать " + path, () => _held[path] = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1));
            }
        }
    }

    public void HoldProgram() => Hold(Directory.EnumerateFiles(programFolder, "*", SearchOption.AllDirectories));

    public void Release(string path)
    {
        lock (_gate)
        {
            if (_held.Remove(path, out var file))
                file.Dispose();
        }
    }

    private void SetFolder(string sddl)
    {
        var info = new DirectoryInfo(programFolder);
        if (sddl == OpenFolder)
            Open(info);
        else
            info.SetAccessControl(Rights(sddl));
    }

    private static DirectorySecurity Rights(string sddl)
    {
        var rights = new DirectorySecurity();
        rights.SetSecurityDescriptorSddlForm(sddl, AccessControlSections.Access);
        return rights;
    }

    /// <summary>Вернуть папке права той, что выше.</summary>
    public static void Open(DirectoryInfo info)
    {
        // Папка стража лежит внутри папки службы, и открывают их два процесса сразу. Успей страж раньше, он унаследует
        // ещё запертые права, и такими они останутся: обновление и удаление споткнутся о них.
        for (var i = 0; !IsOpen(info.GetAccessControl(AccessControlSections.Access)); i++)
        {
            if (i == OpenTries)
                throw new IOException("папка выше всё ещё закрыта");
            if (i > 0)
                Thread.Sleep(250);
            // Каждый раз новый объект: один и тот же .NET записал бы на диск только однажды.
            info.SetAccessControl(Rights(OpenFolder));
        }
    }

    private const int OpenTries = 20;

    public static bool IsOpen(DirectorySecurity rights) => !rights.AreAccessRulesProtected
        && !rights.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Any(r => ((SecurityIdentifier)r.IdentityReference).IsWellKnown(WellKnownSidType.WinCreatorOwnerRightsSid));

    private bool Try(string what, Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log($"{what}: {ex.Message}");
            return false;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var file in _held.Values)
                file.Dispose();
            _held.Clear();
        }
    }
}

public enum PreviousRun { Finished, Killed, Crashed }

/// <summary>
/// Метка «процесс работает» во временном ключе реестра: Windows сама стирает его при перезагрузке.
/// Осталась с прошлого раза, значит, служба кончила не по-хорошему, а не просто выключили компьютер.
/// </summary>
public sealed class RunMarker(string name)
{
    private const string Parent = @"SOFTWARE\PawsOff", Started = "Started", Crashed = "Crashed", Pid = "Pid";

    /// <summary>Поставить метку и узнать, чем кончился прошлый запуск.</summary>
    public (PreviousRun Run, int Pid, DateTimeOffset Since) Set(string exe)
    {
        using var parent = Registry.LocalMachine.CreateSubKey(Parent);
        var previous = PreviousRun.Finished;
        var pid = 0;
        var since = DateTimeOffset.MinValue;
        using (var old = parent.OpenSubKey(name))
        {
            if (old is not null)
            {
                pid = old.GetValue(Pid) as int? ?? 0;
                since = old.GetValue(Started) is long ticks ? new DateTimeOffset(ticks, TimeSpan.Zero) : DateTimeOffset.UtcNow.AddMinutes(-1);
                previous = old.GetValue(Crashed) is not null || CrashRecord.Exists(exe, since) ? PreviousRun.Crashed : PreviousRun.Killed;
            }
        }

        parent.DeleteSubKey(name, throwOnMissingSubKey: false);
        using var marker = parent.CreateSubKey(name, RegistryKeyPermissionCheck.Default, RegistryOptions.Volatile);
        marker.SetValue(Started, DateTimeOffset.UtcNow.Ticks, RegistryValueKind.QWord);
        marker.SetValue(Pid, Environment.ProcessId);
        return (previous, pid, since);
    }

    /// <summary>Служба сама видит, что падает.</summary>
    public void Crash()
    {
        using var marker = Registry.LocalMachine.OpenSubKey($@"{Parent}\{name}", writable: true);
        marker?.SetValue(Crashed, 1);
    }

    public void Clear() => Registry.LocalMachine.DeleteSubKey($@"{Parent}\{name}", throwOnMissingSubKey: false);
}
