using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using Microsoft.Win32;
using PawsOff.Core;
using PawsOff.Core.Catalog;

namespace PawsOff.Protection;

/// <summary>Списки программ, ярлыки, автозапуск и процессы одного пользователя.</summary>
/// <param name="userSid">Чей реестр читать. Служба работает от SYSTEM, и её собственный HKCU не тот.</param>
/// <param name="real">Где лежит файл из охраняемой папки.</param>
public sealed partial class WindowsSources(string userSid, ProfileEnvironment profile, Func<string, string>? real = null) : IScanSources
{
    private const int MaxSettings = 64 * 1024;
    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private readonly Lazy<IReadOnlyList<InstalledProgram>> _installed = new(() => ReadInstalled(userSid));
    private readonly Lazy<IReadOnlyList<LaunchCommand>> _commands = new(() =>
        [.. Shortcuts(profile), .. Autorun(userSid), .. Processes()]);

    private readonly Lazy<IReadOnlyList<string>> _browsers = new(() => ReadBrowsers(userSid));

    public IReadOnlyList<InstalledProgram> Installed => _installed.Value;
    public IReadOnlyList<LaunchCommand> Commands => _commands.Value;
    public IReadOnlyList<string> Browsers => _browsers.Value;

    public string? ProductName(string exe) => NameInside(exe);

    public bool IsSafe(string exe) => IsProtected(exe);

    /// <summary>Файл стоит в Program Files, и вошедший пользователь поменять его и правда не может: без UAC он может всё.</summary>
    internal static bool IsProtected(string exe) => ExeMask.IsForAll(exe)
        && Limited.Run("rights " + exe, ReadLimit, () => PawsOff.Protection.Processes.UserWritable(exe, Environment.ProcessId), out var writable) && !writable;

    // Поиск чужих exe не должен повиснуть из-за одного запертого файла.
    private static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(5);

    internal static string? NameInside(string exe) => VersionOf(exe)?.ProductName;

    /// <summary>См. <see cref="VaultConfig.Product"/>.</summary>
    internal static string? ProductOf(string exe) => VersionOf(exe) is { } v && (v.ProductName ?? "") + "|" + (v.OriginalFilename ?? "") is { Length: > 1 } product ? product : null;

    /// <summary>Как файл назвал его автор. Переименованная программа выдаёт себя этим.</summary>
    internal static string? OriginalOf(string exe)
    {
        var name = VersionOf(exe)?.OriginalFilename?.Trim();
        return name?.EndsWith(".mui", StringComparison.OrdinalIgnoreCase) == true ? name[..^4] : name;
    }

    internal static Version? FileVersion(string exe) => VersionOf(exe) is { } v ? new(v.FileMajorPart, v.FileMinorPart, v.FileBuildPart, v.FilePrivatePart) : null;

    private static FileVersionInfo? VersionOf(string exe) =>
        Limited.Run("version " + exe, ReadLimit, () => Quiet(() => FileVersionInfo.GetVersionInfo(exe)), out var info) ? info : null;

    public string? Publisher(string exe) => Signatures.Publisher(exe);

    public string? RegistryValue(string key, string name)
    {
        var path = key[(key.IndexOf('\\') + 1)..];
        using var opened = Quiet(() => key.StartsWith(@"HKLM\", StringComparison.OrdinalIgnoreCase)
            ? Registry.LocalMachine.OpenSubKey(path) : Registry.Users.OpenSubKey(userSid + "\\" + path));
        // Переменные раскрывает сканер: здесь %USERPROFILE% стал бы профилем SYSTEM.
        return opened?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
    }

    public string? ReadSettings(string path) => ReadText(real?.Invoke(path) ?? path);

    internal static string? ReadText(string path) => Quiet(() =>
    {
        var info = new FileInfo(path);
        return info.Exists && info.Length <= MaxSettings && !info.Attributes.HasFlag(FileAttributes.ReparsePoint) ? File.ReadAllText(path) : null;
    });

    private static List<string> ReadBrowsers(string sid)
    {
        const string clients = @"Clients\StartMenuInternet";
        var result = new List<string>();
        foreach (var (root, path) in new[]
                 {
                     (Registry.LocalMachine, @"SOFTWARE\" + clients), (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\" + clients), (Registry.Users, sid + @"\Software\" + clients),
                 })
        {
            using var list = Quiet(() => root.OpenSubKey(path));
            foreach (var id in list?.GetSubKeyNames() ?? [])
            {
                using var key = Quiet(() => list!.OpenSubKey(id + @"\shell\open\command"));
                if (key?.GetValue(null) is string { Length: > 0 } line && Split(line) is [var exe, ..])
                    result.Add(exe);
            }
        }

        return result;
    }

    private static List<InstalledProgram> ReadInstalled(string sid)
    {
        const string uninstall = @"Microsoft\Windows\CurrentVersion\Uninstall";
        var result = new List<InstalledProgram>();
        foreach (var (root, path) in new[]
                 {
                     (Registry.LocalMachine, @"SOFTWARE\" + uninstall), (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\" + uninstall),
                     (Registry.Users, sid + @"\Software\" + uninstall),
                 })
        {
            using var list = Quiet(() => root.OpenSubKey(path));
            foreach (var id in list?.GetSubKeyNames() ?? [])
            {
                using var key = Quiet(() => list!.OpenSubKey(id));
                // Обновления и части других программ Windows человеку тоже не показывает.
                if (key?.GetValue("DisplayName") is not string { Length: > 0 } name || key.GetValue("SystemComponent") is 1
                    || key.GetValue("ParentKeyName") is not null)
                    continue;
                result.Add(new(name.Trim(), key.GetValue("Publisher") as string, Folder(key.GetValue("InstallLocation")), Icon(key.GetValue("DisplayIcon"))));
            }
        }

        return result;

        static string? Folder(object? value) =>
            (value as string)?.Trim().Trim('"').TrimEnd('\\') is { Length: > 0 } text && Path.IsPathFullyQualified(text) ? text : null;

        static string? Icon(object? value)
        {
            if ((value as string)?.Trim() is not { Length: > 0 } text)
                return null;
            var comma = text.LastIndexOf(',');
            text = (comma > 0 && int.TryParse(text[(comma + 1)..], out _) ? text[..comma] : text).Trim('"');
            return text.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && Path.IsPathFullyQualified(text) ? text : null;
        }
    }

    private static List<LaunchCommand> Shortcuts(ProfileEnvironment profile)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 5, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var result = new List<LaunchCommand>();
        foreach (var folder in new[]
                 {
                     profile.UserProfile + @"\Desktop", profile.AppData + @"\Microsoft\Windows\Start Menu",
                     profile.AppData + @"\Microsoft\Internet Explorer\Quick Launch", profile.ProgramData + @"\Microsoft\Windows\Start Menu",
                     Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
                     Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                 }.Where(f => f.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var file in Quiet(() => Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.lnk", options).ToList() : null) ?? [])
            {
                var parsed = Quiet<(string Target, string Arguments)?>(() =>
                    new FileInfo(file).Length <= ShortcutFile.MaxSize ? ShortcutFile.Parse(File.ReadAllBytes(file)) : null);
                if (parsed is { } link && link.Target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    result.Add(new(link.Target, Split("x " + link.Arguments).Skip(1).ToArray()));
            }
        }

        return result;
    }

    private static List<LaunchCommand> Autorun(string sid)
    {
        var result = new List<LaunchCommand>();
        foreach (var (root, path) in new[] { (Registry.Users, sid + "\\" + Run), (Registry.LocalMachine, Run) })
        {
            using var key = Quiet(() => root.OpenSubKey(path));
            foreach (var name in key?.GetValueNames() ?? [])
            {
                if (key!.GetValue(name) is string { Length: > 0 } line && Split(line) is [var exe, .. var rest])
                    result.Add(new(exe, rest));
            }
        }

        return result;
    }

    private static List<LaunchCommand> Processes()
    {
        var result = new List<LaunchCommand>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                using var handle = OpenProcess(0x1000, false, process.Id);
                if (handle.IsInvalid)
                    continue;
                var size = 1024;
                var path = new StringBuilder(size);
                if (!QueryFullProcessImageName(handle, 0, path, ref size))
                    continue;
                result.Add(new(path.ToString(), CommandLine(handle) is { Length: > 0 } line ? Split(line).Skip(1).ToArray() : []));
            }
        }

        // Браузер это десятки процессов с одинаковыми параметрами профиля.
        return [.. result.DistinctBy(c => c.Exe + "\0" + string.Join('\0', c.Arguments), StringComparer.OrdinalIgnoreCase)];
    }

    internal static string? CommandLine(SafeHandle process)
    {
        const int commandLine = 60;
        _ = NtQueryInformationProcess(process, commandLine, IntPtr.Zero, 0, out var size);
        if (size is <= 0 or > 1 << 20)
            return null;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            // UNICODE_STRING: длина в байтах, потом указатель на текст в этом же буфере.
            return NtQueryInformationProcess(process, commandLine, buffer, size, out _) == 0
                ? Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, IntPtr.Size), (ushort)Marshal.ReadInt16(buffer) / 2) : null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    internal static string[] Split(string line)
    {
        var list = CommandLineToArgvW(line, out var count);
        if (list == IntPtr.Zero)
            return [];
        try
        {
            return [.. Enumerable.Range(0, count).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(list, i * IntPtr.Size))!)];
        }
        finally
        {
            LocalFree(list);
        }
    }

    // Чего не прочитали, того нет: скан из-за одного закрытого ключа не прерываем.
    private static T? Quiet<T>(Func<T?> read)
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            return default;
        }
    }

    [DllImport("kernel32.dll")]
    private static extern Microsoft.Win32.SafeHandles.SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeHandle process, uint flags, StringBuilder path, ref int size);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(SafeHandle process, int what, IntPtr buffer, int size, out int needed);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr CommandLineToArgvW(string line, out int count);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
