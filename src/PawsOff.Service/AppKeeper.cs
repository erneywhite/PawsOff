using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using PawsOff.Core;
using PawsOff.Hosting;
using PawsOff.Ipc;

namespace PawsOff.Service;

/// <summary>
/// Держит окно программы запущенным в каждом сеансе, где сидит пользователь. Окно запускает сама
/// служба, поэтому у администратора оно получает полные права: обычная программа не может ни закрыть
/// его, ни нажать в нём кнопку. Команды по каналу служба принимает только от своих окон.
/// </summary>
public sealed class AppKeeper(string appPath, Action<string> log, Action resume, Action<bool, ProcessKey> windowLost, Action<IReadOnlyList<ProcessKey>>? windowsChanged = null) : IDisposable
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);

    private sealed class Window
    {
        public SafeProcessHandle? Process;
        public int Pid;
        public DateTimeOffset Born;
        public ProcessKey Key => new(Pid, Born);
        public long StartedAt;
        public RestartDelay Delay = new();
        public long NextStartAt;
    }

    private readonly Dictionary<int, Window> _windows = [];
    private readonly Lock _gate = new();
    private Timer? _timer;
    private bool _paused;
    private bool _open;
    private volatile int[] _pids = [];

    public void Start() => _timer = new Timer(_ => Check(), null, TimeSpan.Zero, Tick);

    /// <summary>То же без блокировки: спрашивает охрана посреди обращения к файлу, ждать ей нельзя.</summary>
    public bool OwnsQuick(int pid) => _pids.Contains(pid);

    /// <summary>Наше ли это окно. Копию программы, которую запустил кто-то другой, служба не слушает.</summary>
    public bool Owns(int pid)
    {
        lock (_gate)
            return _windows.Values.Any(w => w.Pid == pid && w.Process is { } p && IsRunning(p));
    }

    /// <summary>
    /// После выхода по PIN окно не возвращаем, пока человек сам не откроет программу: тогда охрана
    /// включается снова.
    /// </summary>
    public void SetPaused(bool paused)
    {
        lock (_gate)
            _paused = paused;
    }

    private void Check()
    {
        if (!_gate.TryEnter())
            return;
        try
        {
            if (_paused)
            {
                if (!Strangers().Any(p => !Owns(p)))
                    return;
                log("программу открыли, включаю охрану");
                _open = true;
                resume();
            }

            var sessions = ActiveSessions();
            foreach (var session in _windows.Keys.Except(sessions).ToArray())
            {
                // Отключённый сеанс RDP окно не теряет, поэтому забываем только закрытые окна.
                if (_windows[session].Process is { } process && IsRunning(process))
                    continue;
                _windows[session].Process?.Dispose();
                _windows.Remove(session);
            }

            foreach (var session in sessions)
            {
                try
                {
                    Keep(session);
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                {
                    var window = _windows[session];
                    window.NextStartAt = Environment.TickCount64 + (long)window.Delay.Next(TimeSpan.Zero).TotalMilliseconds;
                    log($"окно в сеансе {session} не запустилось: {ex.Message}");
                }
            }
        }
        finally
        {
            _gate.Exit();
        }
    }

    private void Keep(int session)
    {
        if (!_windows.TryGetValue(session, out var window))
            _windows[session] = window = new Window();
        var now = Environment.TickCount64;
        if (window.Process is { } process)
        {
            if (IsRunning(process))
                return;
            GetExitCodeProcess(process, out var code);
            process.Dispose();
            window.Process = null;
            RememberPids();
            // 0 это обычный выход, 0x40010004 Windows ставит при завершении сеанса.
            if (code is not (0 or 0x40010004))
                windowLost(CrashRecord.Exists(appPath, DateTimeOffset.UtcNow.AddMilliseconds(window.StartedAt - now)), window.Key);
            var delay = window.Delay.Next(TimeSpan.FromMilliseconds(now - window.StartedAt));
            window.NextStartAt = now + (long)delay.TotalMilliseconds;
            log($"окно в сеансе {session} закрылось, код 0x{code:X}, запуск через {delay.TotalSeconds:0} с");
        }

        if (now < window.NextStartAt)
            return;
        CloseStrangers(session);
        Launch(session, window);
        window.StartedAt = now;
        log($"окно в сеансе {session} запущено, pid {window.Pid}");
    }

    private void RememberPids()
    {
        _pids = [.. _windows.Values.Where(w => w.Process is not null).Select(w => w.Pid)];
        windowsChanged?.Invoke([.. _windows.Values.Where(w => w.Process is not null).Select(w => w.Key)]);
    }

    private List<int> Strangers()
    {
        var result = new List<int>();
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(appPath)))
        {
            using (process)
            {
                if (string.Equals(ExePathClientVerifier.TryGetImagePath(process.Id), appPath, StringComparison.OrdinalIgnoreCase))
                    result.Add(process.Id);
            }
        }

        return result;
    }

    // Чужая копия нашей программы (или окно, оставшееся от прошлого запуска службы) заняла бы место в трее.
    private void CloseStrangers(int session)
    {
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(appPath)))
        {
            using (process)
            {
                try
                {
                    if (process.SessionId == session
                        && string.Equals(ExePathClientVerifier.TryGetImagePath(process.Id), appPath, StringComparison.OrdinalIgnoreCase))
                    {
                        process.Kill();
                        process.WaitForExit(2000);
                    }
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                {
                    log($"старое окно {process.Id} не закрылось: {ex.Message}");
                }
            }
        }
    }

    private void Launch(int session, Window window)
    {
        if (!WTSQueryUserToken(session, out var userToken))
            throw new Win32Exception();
        using (userToken)
        using (var token = PrimaryToken(userToken))
        {
            var environment = Marshal.StringToHGlobalUni(UserEnvironment.Block(
                Environment.GetEnvironmentVariables(EnvironmentVariableTarget.Machine), ProfileFolder(token), UserName(session)));
            try
            {
                var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = @"winsta0\default" };
                // Пока номер процесса не записан, он стоит: иначе канал отверг бы своё же окно.
                if (!CreateProcessAsUser(token, appPath, new($"\"{appPath}\" --service{(_open ? " --open" : "")}\0"), IntPtr.Zero, IntPtr.Zero, false,
                        Suspended | UnicodeEnvironment, environment, Path.GetDirectoryName(appPath)!, ref startup, out var info))
                    throw new Win32Exception();
                window.Process = new SafeProcessHandle(info.Process, true);
                window.Pid = info.ProcessId;
                window.Born = ProcessClock.Of(window.Process) ?? DateTimeOffset.UtcNow;
                RememberPids();
                _open = false;
                _ = ResumeThread(info.Thread);
                CloseHandle(info.Thread);
            }
            finally
            {
                Marshal.FreeHGlobal(environment);
            }
        }
    }

    // У администратора с включённым UAC два токена: в сеансе урезанный, полный привязан к нему.
    private static SafeAccessTokenHandle PrimaryToken(SafeAccessTokenHandle user)
    {
        const int typeInfo = 18, linkedInfo = 19, limited = 3;
        var source = user;
        if (GetTokenInformation(user, typeInfo, out int type, sizeof(int), out _) && type == limited
            && GetTokenInformation(user, linkedInfo, out IntPtr linked, IntPtr.Size, out _))
            source = new SafeAccessTokenHandle(linked);
        const uint maximumAllowed = 0x02000000;
        if (!DuplicateTokenEx(source, maximumAllowed, IntPtr.Zero, 2, 1, out var primary))
            throw new Win32Exception();
        if (!ReferenceEquals(source, user))
            source.Dispose();
        return primary;
    }

    private static string ProfileFolder(SafeAccessTokenHandle token)
    {
        var size = 1024;
        var buffer = new char[size];
        if (!GetUserProfileDirectory(token, buffer, ref size))
            throw new Win32Exception();
        return new string(buffer, 0, size - 1);
    }

    private static string UserName(int session)
    {
        const int userName = 5;
        if (!WTSQuerySessionInformation(IntPtr.Zero, session, userName, out var text, out _))
            throw new Win32Exception();
        try
        {
            return Marshal.PtrToStringUni(text) ?? "";
        }
        finally
        {
            WTSFreeMemory(text);
        }
    }

    private static List<int> ActiveSessions()
    {
        var result = new List<int>();
        if (!WTSEnumerateSessions(IntPtr.Zero, 0, 1, out var list, out var count))
            return result;
        for (var i = 0; i < count; i++)
        {
            var session = Marshal.PtrToStructure<SessionInfo>(list + i * Marshal.SizeOf<SessionInfo>());
            // 0 это Active. На экране входа сеанс тоже активен, но пользователя в нём ещё нет.
            if (session.State == 0 && session.Id != 0 && WTSQueryUserToken(session.Id, out var token))
            {
                token.Dispose();
                result.Add(session.Id);
            }
        }

        WTSFreeMemory(list);
        return result;
    }

    private static bool IsRunning(SafeProcessHandle process) => WaitForSingleObject(process, 0) == 0x102;

    /// <summary>Закрыть свои окна: после аварийного выхода они не нужны.</summary>
    public void CloseWindows()
    {
        _timer?.Dispose();
        lock (_gate)
        {
            foreach (var window in _windows.Values)
            {
                if (window.Process is { } process)
                    TerminateProcess(process, 0);
            }
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        lock (_gate)
        {
            // Окна остаются: по ним видно, что связи со службой нет.
            foreach (var window in _windows.Values)
                window.Process?.Dispose();
            _windows.Clear();
        }
    }

    private const uint Suspended = 0x4, UnicodeEnvironment = 0x400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved;
        public string? Desktop;
        public string? Title;
        public int X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        public short Show, Reserved2Size;
        public IntPtr Reserved2, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SessionInfo
    {
        public int Id;
        public IntPtr Name;
        public int State;
    }

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQueryUserToken(int session, out SafeAccessTokenHandle token);

    [DllImport("wtsapi32.dll", EntryPoint = "WTSEnumerateSessionsW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSEnumerateSessions(IntPtr server, int reserved, int version, out IntPtr list, out int count);

    [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformation(IntPtr server, int session, int what, out IntPtr text, out int size);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int what, out int value, int size, out int needed);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int what, out IntPtr value, int size, out int needed);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(
        SafeAccessTokenHandle token, uint access, IntPtr attributes, int level, int type, out SafeAccessTokenHandle result);

    [DllImport("userenv.dll", EntryPoint = "GetUserProfileDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserProfileDirectory(SafeAccessTokenHandle token, [Out] char[] path, ref int size);

    [DllImport("advapi32.dll", EntryPoint = "CreateProcessAsUserW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessAsUser(
        SafeAccessTokenHandle token, string application, System.Text.StringBuilder commandLine, IntPtr processAttributes,
        IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, IntPtr environment,
        string directory, ref StartupInfo startup, out ProcessInformation info);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint code);

    [DllImport("kernel32.dll")]
    private static extern uint ResumeThread(IntPtr thread);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint code);
}

/// <summary>Паузы между запусками: если окно падает сразу, служба не должна грузить этим компьютер.</summary>
public sealed class RestartDelay
{
    private static readonly TimeSpan Healthy = TimeSpan.FromSeconds(30);
    private int _failures;

    public TimeSpan Next(TimeSpan lived)
    {
        _failures = lived >= Healthy ? 0 : _failures;
        var delay = TimeSpan.FromSeconds(Math.Min(60, 1 << Math.Min(_failures, 6)));
        _failures++;
        return delay;
    }
}

/// <summary>
/// Переменные для окна с полными правами. Свои переменные пользователя туда попадать не должны: их меняет
/// любая программа, а через DOTNET_STARTUP_HOOKS или CORECLR_PROFILER так загружают чужой код.
/// </summary>
public static class UserEnvironment
{
    public static string Block(IDictionary machine, string profile, string userName)
    {
        var variables = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in machine)
            variables[(string)entry.Key] = Environment.ExpandEnvironmentVariables((string?)entry.Value ?? "");
        foreach (var name in new[] { "SystemRoot", "SystemDrive", "ProgramData", "ProgramFiles", "ProgramFiles(x86)", "CommonProgramFiles", "COMPUTERNAME" })
        {
            if (Environment.GetEnvironmentVariable(name) is { } value)
                variables[name] = value;
        }

        variables["USERPROFILE"] = profile;
        variables["HOMEDRIVE"] = profile[..2];
        variables["HOMEPATH"] = profile[2..];
        variables["USERNAME"] = userName;
        variables["APPDATA"] = profile + @"\AppData\Roaming";
        variables["LOCALAPPDATA"] = profile + @"\AppData\Local";
        variables["TEMP"] = variables["TMP"] = profile + @"\AppData\Local\Temp";
        return string.Concat(variables.Select(v => $"{v.Key}={v.Value}\0")) + "\0";
    }
}
