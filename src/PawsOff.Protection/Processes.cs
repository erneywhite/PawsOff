using System.Net;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using PawsOff.Core;

namespace PawsOff.Protection;

/// <summary>Сведения о чужих процессах. Всё только читает.</summary>
internal static class Processes
{
    public static SafeProcessHandle Open(int pid, int access) => Native.OpenProcess(access, false, pid);

    public static string? ImagePath(SafeProcessHandle process)
    {
        var buffer = new StringBuilder(32768);
        var size = buffer.Capacity;
        return Native.QueryFullProcessImageName(process, 0, buffer, ref size) ? ModuleCheck.UsualPath(buffer.ToString()) : null;
    }

    public static long? StartTime(SafeProcessHandle process) =>
        Native.GetProcessTimes(process, out var created, out _, out _, out _) ? created : null;

    public static ProcessInfo? Describe(int pid)
    {
        using var process = Open(pid, Native.ProcessQueryLimited);
        if (process.IsInvalid || StartTime(process) is not { } start || ImagePath(process) is not { } path)
            return null;
        return new ProcessInfo(pid, DateTimeOffset.FromFileTime(start), path, Signatures.Publisher(path));
    }

    /// <summary>SID того, от чьего имени работает процесс; null, если узнать не дали.</summary>
    public static string? UserOf(SafeProcessHandle process)
    {
        if (!Native.OpenProcessToken(process, (uint)TokenAccessLevels.Query, out var token))
            return null;
        using (token)
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
            return identity.User?.Value;
    }

    /// <summary>
    /// У кого работает программа: чей это сеанс. От чьего она имени, говорит меньше: запущенная с правами другого
    /// администратора всё равно пришла к тому, кто сидит за экраном.
    /// </summary>
    /// <param name="process">Держит номер занятым, поэтому <paramref name="pid"/> не достанется другому.</param>
    /// <returns>SID; null, если её запустил не человек.</returns>
    public static string? PersonOf(int pid, SafeProcessHandle process)
    {
        if (Native.ProcessIdToSessionId(pid, out var session) && session != 0 && Native.WTSQueryUserToken(session, out var token))
        {
            using (token)
            using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
                return identity.User?.Value;
        }

        // Сеанс служб: там бывают и задания планировщика от имени человека. Второй вид SID у учётных записей Entra.
        return UserOf(process) is { } sid && (sid.StartsWith("S-1-5-21-", StringComparison.Ordinal) || sid.StartsWith("S-1-12-1-", StringComparison.Ordinal)) ? sid : null;
    }

    /// <summary>Есть ли ещё на компьютере такая учётная запись.</summary>
    public static bool HasProfile(string sid)
    {
        try
        {
            using var profile = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + sid);
            return profile is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return true;
        }
    }

    /// <summary>С какими переменными окружения запущен процесс; null, если память прочитать не дали.</summary>
    /// <param name="process">Нужны права ProcessQuery и ProcessVmRead.</param>
    public static string[]? Environment(SafeProcessHandle process)
    {
        // PEB, в нём указатель на параметры запуска, в них сам блок и его размер. Смещения для 64-битной Windows,
        // у 32-битных программ такая же 64-битная копия.
        const int basicInformation = 0, parametersInPeb = 0x20, blockInParameters = 0x80, sizeInParameters = 0x3F0, most = 1 << 20;
        var basic = new long[6];
        if (Native.NtQueryInformationProcess(process, basicInformation, basic, basic.Length * sizeof(long), out _) != 0)
            return null;
        if (Pointer(process, basic[1] + parametersInPeb) is not (> 0 and var parameters)
            || Pointer(process, parameters + blockInParameters) is not (> 0 and var block)
            || Pointer(process, parameters + sizeInParameters) is not (> 0 and <= most and var size))
            return null;
        var bytes = new byte[size];
        return Native.ReadProcessMemory(process, (nint)block, bytes, (nint)size, out var read) && read == (nint)size
            ? System.Text.Encoding.Unicode.GetString(bytes).Split('\0', StringSplitOptions.RemoveEmptyEntries) : null;
    }

    private static long? Pointer(SafeProcessHandle process, long address)
    {
        var bytes = new byte[sizeof(long)];
        return Native.ReadProcessMemory(process, (nint)address, bytes, bytes.Length, out var read) && read == bytes.Length ? BitConverter.ToInt64(bytes) : null;
    }

    public static bool IsSame(string path, string exe, IReadOnlyList<string> masks) =>
        string.Equals(path, exe, StringComparison.OrdinalIgnoreCase) || masks.Any(m => ExeMask.Matches(m, path));

    /// <summary>Командные строки всех процессов программы, какие удалось прочитать.</summary>
    public static IReadOnlyList<string> CommandLines(string exe, IReadOnlyList<string> masks)
    {
        var lines = new List<string>();
        var names = masks.Append(exe).Select(m => Path.GetFileNameWithoutExtension(m)).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var process in names.SelectMany(n => System.Diagnostics.Process.GetProcessesByName(n)))
        {
            using (process)
            {
                using var handle = Open(process.Id, Native.ProcessQueryLimited);
                if (!handle.IsInvalid && ImagePath(handle) is { } path && IsSame(path, exe, masks) && WindowsSources.CommandLine(handle) is { } line)
                    lines.Add(line);
            }
        }

        return lines;
    }

    /// <summary>Открыта ли сейчас программа из этого файла, другая её версия или помощник: он тоже держит файлы.</summary>
    public static bool IsRunning(string exe, IReadOnlyList<string> masks) => Running(exe, masks).Any();

    internal static readonly string Explorer = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.Windows), "explorer.exe");

    /// <summary>Настоящий ли это Проводник: в папку Windows без прав администратора свой файл не положить.</summary>
    public static bool IsExplorer(int pid)
    {
        using var process = Open(pid, Native.ProcessQueryLimited);
        return !process.IsInvalid && string.Equals(ImagePath(process), Explorer, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Пути открытых процессов программы.</summary>
    public static IEnumerable<string> Running(string exe, IReadOnlyList<string> masks) => RunningWithPids(exe, masks).Select(p => p.Path);

    public static IEnumerable<(int Pid, string Path)> RunningWithPids(string exe, IReadOnlyList<string> masks)
    {
        var names = masks.Append(exe).Select(m => Path.GetFileNameWithoutExtension(m)).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var process in names.SelectMany(n => System.Diagnostics.Process.GetProcessesByName(n)))
        {
            using (process)
            using (var handle = Open(process.Id, Native.ProcessQueryLimited))
            {
                if (!handle.IsInvalid && ImagePath(handle) is { } path && IsSame(path, exe, masks))
                    yield return (process.Id, path);
            }
        }
    }

    /// <summary>Номер процесса → номер родителя.</summary>
    public static Dictionary<int, int> Parents()
    {
        var result = new Dictionary<int, int>();
        var snapshot = Native.CreateToolhelp32Snapshot(2, 0);
        if (snapshot == new IntPtr(-1))
            return result;
        try
        {
            var entry = new Native.ProcessEntry { Size = Marshal.SizeOf<Native.ProcessEntry>() };
            for (var ok = Native.Process32First(snapshot, ref entry); ok; ok = Native.Process32Next(snapshot, ref entry))
                result[entry.Pid] = entry.Parent;
        }
        finally
        {
            Native.CloseHandle(snapshot);
        }

        return result;
    }

    // Номер родителя мог достаться другому процессу: настоящий потомок всегда моложе.
    public static bool StartedAfter(int child, int parent)
    {
        using var a = Open(child, Native.ProcessQueryLimited);
        using var b = Open(parent, Native.ProcessQueryLimited);
        return !a.IsInvalid && !b.IsInvalid && StartTime(a) >= StartTime(b);
    }

    /// <summary>Родители по одному: подпись у каждого читается сколько угодно, и уже найденных терять не хочется.</summary>
    public static int Ancestry(int pid, Action<ProcessInfo> found, int limit = 6)
    {
        var parents = Parents();
        var count = 0;
        while (count < limit && parents.TryGetValue(pid, out var parent) && parent > 4 && StartedAfter(pid, parent)
               && Describe(parent) is { } info)
        {
            found(info);
            count++;
            pid = parent;
        }

        return count;
    }

    /// <summary>Установленные соединения TCP процесса, адреса получателей.</summary>
    public static IReadOnlyList<string> Connections(int pid)
    {
        var result = new List<string>();
        Read(2, 24, row => Add(row, 0, 20, 12, 16, 4));
        Read(23, 56, row => Add(row, 48, 52, 24, 44, 16));
        return result.Distinct().ToArray();

        void Add(byte[] row, int state, int owner, int address, int port, int addressSize)
        {
            if (BitConverter.ToInt32(row, state) != 5 || BitConverter.ToInt32(row, owner) != pid)
                return;
            var ip = new IPAddress(row.AsSpan(address, addressSize));
            if (!IPAddress.IsLoopback(ip))
                result.Add(new IPEndPoint(ip, (row[port] << 8) | row[port + 1]).ToString());
        }

        static void Read(int family, int rowSize, Action<byte[]> visit)
        {
            const int ownerPidAll = 5;
            var size = 0;
            Native.GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, ownerPidAll, 0);
            for (var attempt = 0; attempt < 3; attempt++)
            {
                size += 4096;
                var table = Marshal.AllocHGlobal(size);
                try
                {
                    if (Native.GetExtendedTcpTable(table, ref size, false, family, ownerPidAll, 0) != 0)
                        continue;
                    var count = Marshal.ReadInt32(table);
                    var row = new byte[rowSize];
                    for (var i = 0; i < count; i++)
                    {
                        Marshal.Copy(table + 4 + i * rowSize, row, 0, rowSize);
                        visit(row);
                    }

                    return;
                }
                finally
                {
                    Marshal.FreeHGlobal(table);
                }
            }
        }
    }

    /// <summary>
    /// Может ли пользователь этого процесса без прав администратора менять файл или его папку.
    /// Если узнать нельзя, считаем, что может.
    /// shortcut: не проверяем, можно ли переименовать папки выше. При выключенном UAC пользователь
    /// пишет почти везде, правило станет строже: проверить на ложные отказы до выпуска.
    /// </summary>
    public static bool UserWritable(string path, int pid)
    {
        if (UserToken(pid) is not { } token)
            return true;
        using (token)
        {
            return WindowsIdentity.RunImpersonated(token, () =>
                CanOpen(Path.GetDirectoryName(path) ?? path, 2) || CanOpen(path, 2)
                || CanOpen(path, Native.WriteDac) || CanOpen(path, Native.Delete));
        }
    }

    private static SafeAccessTokenHandle? UserToken(int pid)
    {
        if (Native.ProcessIdToSessionId(pid, out var session) && session != 0 && Native.WTSQueryUserToken(session, out var token))
            return token;
        return Native.WTSQueryUserToken(Native.WTSGetActiveConsoleSessionId(), out token) ? token : null;
    }

    private static bool CanOpen(string path, uint access)
    {
        using var file = Native.CreateFile(path, access, Native.ShareAll, IntPtr.Zero, Native.OpenExisting, Native.BackupSemantics, IntPtr.Zero);
        // Файл запущенной программы на запись не открыть из-за блокировки (32), права при этом есть.
        return !file.IsInvalid || Marshal.GetLastWin32Error() == 32;
    }
}
