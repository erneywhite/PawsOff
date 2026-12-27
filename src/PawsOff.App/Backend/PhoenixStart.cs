using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using PawsOff.Core;

namespace PawsOff.App.Backend;

public enum LaunchKind { Autostart, Link, Shortcut }

/// <summary>Одно место, откуда запускают Discord.</summary>
/// <param name="Read">null, если места уже нет.</param>
public sealed record LaunchLine(LaunchKind Kind, string Where, Func<string?> Read, Action<string> Write);

/// <summary>
/// Phoenix держит вход в диспетчере учётных данных Windows, а его читает любая программа человека. С параметром
/// «--secrets file» вход лежит в папке Phoenix, и её я закрываю. Хватает одного запуска без параметра, чтобы
/// вход вернулся в диспетчер, поэтому параметр нужен везде, откуда Discord запускают.
/// </summary>
public sealed partial class PhoenixStart(Func<IReadOnlyList<LaunchLine>> find, Func<IReadOnlyDictionary<int, string?>> running, Action forgetLogins)
{
    public const string Id = "discord-phoenix";
    private const string Key = "--secrets file";

    public static PhoenixStart ForThisUser() => new(FindLines, Running, ForgetLogins);

    public static bool Has(string line) => HasKey().IsMatch(line);

    public static string Add(string line)
    {
        if (Has(line))
            return line;
        line = OtherKey().Replace(line, "");
        // Пускач передаёт программе только то, что внутри этих кавычек.
        if (Inner().Match(line) is { Success: true } inner)
            return line.Insert(inner.Groups[1].Index + inner.Groups[1].Length, (inner.Groups[1].Length > 0 ? " " : "") + Key);
        if (line.Contains("--processStart ", StringComparison.OrdinalIgnoreCase))
            return $"{line.TrimEnd()} --process-start-args \"{Key}\"";
        // Всё после «--» Phoenix считает ссылкой.
        if (line.IndexOf("--url", StringComparison.OrdinalIgnoreCase) is >= 0 and var url)
            return line.Insert(url, Key + " ");
        return line.Length == 0 ? Key : $"{line.TrimEnd()} {Key}";
    }

    public static string Remove(string line) => HasKey().Replace(OnlyKey().Replace(line, ""), "").Trim();

    public IReadOnlyList<LaunchLine> Lines() => find();

    /// <returns>Места, где параметр поставить не вышло.</returns>
    public IReadOnlyList<LaunchLine> AddKey() => Change(Add);

    public IReadOnlyList<LaunchLine> RemoveKey() => Change(l => Has(l) ? Remove(l) : l);

    /// <summary>Номера процессов Phoenix и то, есть ли у них параметр.</summary>
    public IReadOnlyDictionary<int, bool> Processes() =>
        // Строку запуска прочитать не вышло: зря не пугаем.
        running().ToDictionary(p => p.Key, p => p.Value is null || Has(p.Value));

    /// <summary>Стереть старый вход из диспетчера учётных данных. Только когда новый вход уже в закрытой папке.</summary>
    public void ForgetOldLogins() => forgetLogins();

    private List<LaunchLine> Change(Func<string, string> change)
    {
        var failed = new List<LaunchLine>();
        foreach (var line in find())
        {
            try
            {
                if (line.Read() is { } old && change(old) is var now && now != old)
                    line.Write(now);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or System.Security.SecurityException or System.ComponentModel.Win32Exception)
            {
                failed.Add(line);
            }
        }

        return failed;
    }

    [GeneratedRegex(@"\s*--secrets[\s=]+file\b", RegexOptions.IgnoreCase)]
    private static partial Regex HasKey();

    [GeneratedRegex(@"\s*--secrets[\s=]+(auto|keychain)\b", RegexOptions.IgnoreCase)]
    private static partial Regex OtherKey();

    [GeneratedRegex("--process-start-args\\s+\"([^\"]*)\"", RegexOptions.IgnoreCase)]
    private static partial Regex Inner();

    [GeneratedRegex("\\s*--process-start-args\\s+\"--secrets file\"", RegexOptions.IgnoreCase)]
    private static partial Regex OnlyKey();

    // ---- Этот компьютер ----

    private static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Discord");

    private static bool IsDiscord(string? path) => path is not null
        && (path.Equals(Path.Combine(Root, "Discord.exe"), StringComparison.OrdinalIgnoreCase) || ExeMask.Matches(Path.Combine(Root, @"phoenix-*\Discord.exe"), path));

    private static IReadOnlyList<LaunchLine> FindLines()
    {
        var lines = new List<LaunchLine>();
        foreach (var (kind, key, name) in new[]
                 {
                     (LaunchKind.Autostart, @"Software\Microsoft\Windows\CurrentVersion\Run", "Discord"),
                     (LaunchKind.Link, @"Software\Classes\discord\shell\open\command", ""),
                 })
        {
            if (Value(key, name) is { } value && value.TrimStart().TrimStart('"').StartsWith(Root + @"\", StringComparison.OrdinalIgnoreCase))
                lines.Add(new(kind, $@"HKCU\{key}", () => Value(key, name), line => SetValue(key, name, line)));
        }

        var all = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 6 };
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        foreach (var (folder, options) in new[]
                 {
                     (Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), all),
                     (Path.Combine(appData, @"Microsoft\Internet Explorer\Quick Launch"), all),
                     (Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), new EnumerationOptions { IgnoreInaccessible = true }),
                 })
        {
            if (!Directory.Exists(folder))
                continue;
            foreach (var file in Directory.EnumerateFiles(folder, "*.lnk", options))
            {
                if (IsDiscord(Shortcut(file, s => (string?)s.TargetPath)))
                {
                    lines.Add(new(LaunchKind.Shortcut, file, () => File.Exists(file) ? Shortcut(file, s => (string?)s.Arguments) : null, line => PlainRights.RunShell(() => Shortcut(file, s =>
                    {
                        s.Arguments = line;
                        s.Save();
                        return null;
                    }))));
                }
            }
        }

        return lines;
    }

    private static string? Value(string key, string name)
    {
        using var opened = Registry.CurrentUser.OpenSubKey(key);
        return opened?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
    }

    private static void SetValue(string key, string name, string value)
    {
        using var opened = Registry.CurrentUser.OpenSubKey(key, writable: true);
        opened?.SetValue(name, value, opened.GetValueKind(name));
    }

    // Через оболочку Windows, а не своим разбором: она сохранит в ярлыке всё, чего мы не знаем.
    private static string? Shortcut(string file, Func<dynamic, string?> act)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", throwOnError: true)!)!;
        dynamic? link = null;
        try
        {
            link = shell.CreateShortcut(file);
            return act(link);
        }
        catch (Exception ex) when (ex is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            throw new IOException(ex.Message, ex);
        }
        finally
        {
            if (link is not null)
                Marshal.FinalReleaseComObject(link);
            Marshal.FinalReleaseComObject(shell);
        }
    }

    private static Dictionary<int, string?> Running()
    {
        var found = new Dictionary<int, string?>();
        foreach (var process in System.Diagnostics.Process.GetProcessesByName("Discord"))
        {
            using (process)
            {
                if (ProgramRestart.PathOf(process.Id) is { } path && ExeMask.Matches(Path.Combine(Root, @"phoenix-*\Discord.exe"), path))
                    found[process.Id] = ProgramRestart.CommandLineOf(process.Id);
            }
        }

        return found;
    }

    [GeneratedRegex(@"^\d{15,21}:token\.com\.discord\.libdiscord\.storage\.discord$")]
    private static partial Regex OldLogin();

    // Смотрим только на имена записей, сам вход нам не нужен.
    private static void ForgetLogins()
    {
        const int generic = 1;
        if (!CredEnumerate(null, 0, out var count, out var list))
            return;
        var names = new List<string>();
        try
        {
            for (var i = 0; i < count; i++)
            {
                var item = Marshal.ReadIntPtr(list, i * IntPtr.Size);
                // CREDENTIAL: Flags, Type, затем указатель на TargetName.
                if (Marshal.ReadInt32(item, 4) == generic && Marshal.PtrToStringUni(Marshal.ReadIntPtr(item, 8)) is { } name && OldLogin().IsMatch(name))
                    names.Add(name);
            }
        }
        finally
        {
            CredFree(list);
        }

        foreach (var name in names)
            CredDelete(name, generic, 0);
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "CredEnumerateW", SetLastError = true)]
    private static extern bool CredEnumerate(string? filter, int flags, out int count, out IntPtr list);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "CredDeleteW", SetLastError = true)]
    private static extern bool CredDelete(string name, int type, int flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);
}
