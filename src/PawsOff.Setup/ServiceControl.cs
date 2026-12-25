using System.ComponentModel;
using System.Runtime.InteropServices;

namespace PawsOff.Setup;

/// <summary>Завести, запустить и убрать службу Windows.</summary>
public static class ServiceControl
{
    private const uint AllAccess = 0xF01FF, ManagerAccess = 0x0003, Delete = 0x10000, Change = 0x2, Query = 0x4, Start = 0x10, Stop = 0x20;
    private const int AccessDenied = 5, NoSuchControl = 1052, CannotNow = 1061, NotFound = 1060, AlreadyRunning = 1056, NotActive = 1062, MarkedForDelete = 1072;
    private const uint Stopped = 1, StartPending = 2, Running = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct Status
    {
        public uint Type, State, Accepted, ExitCode, ServiceCode, CheckPoint, WaitHint;
    }

    public static bool Exists(string name) => With(name, Query, _ => true, mayMiss: true);

    public static void Create(string name, string title, string exe, string? dependsOn)
    {
        const uint ownProcess = 0x10, auto = 2, normalError = 1;
        var manager = OpenSCManager(null, null, ManagerAccess);
        if (manager == IntPtr.Zero)
            throw new Win32Exception();
        // Только что удалённая служба числится, пока её кто-то держит, например открытое окно «Службы».
        var (handle, error) = (IntPtr.Zero, 0);
        for (var i = 0; i < 20; i++)
        {
            handle = CreateService(manager, name, title, AllAccess, ownProcess, auto, normalError, $"\"{exe}\"", null, IntPtr.Zero,
                dependsOn is null ? null : dependsOn + "\0", null, null);
            error = Marshal.GetLastPInvokeError();
            if (handle != IntPtr.Zero || error != MarkedForDelete)
                break;
            Thread.Sleep(250);
        }

        CloseServiceHandle(manager);
        if (handle == IntPtr.Zero)
            throw new SetupException(SetupProblem.Service, new Win32Exception(error).Message, error);
        CloseServiceHandle(handle);
    }

    /// <summary>Запустить и дождаться, пока служба скажет, что работает.</summary>
    public static void Launch(string name, TimeSpan limit) => With(name, Query | Start, service =>
    {
        if (!StartService(service, 0, IntPtr.Zero) && Marshal.GetLastPInvokeError() is var error and not AlreadyRunning)
            throw new SetupException(SetupProblem.Service, new Win32Exception(error).Message, error);
        var state = Wait(service, StartPending, limit);
        return state.State == Running ? true : throw new SetupException(SetupProblem.Service, $"{name} не запустилась", (int)state.ExitCode);
    });

    public static bool IsRunning(string name) => With(name, Query, service => Wait(service, 0, TimeSpan.Zero).State == Running, mayMiss: true);

    /// <summary>Вернуть автозапуск: его снимает аварийный выход.</summary>
    public static void EnableAutostart(string name) => With(name, Change, service =>
    {
        const uint same = 0xFFFFFFFF, auto = 2;
        return ChangeServiceConfig(service, same, auto, same, null, null, IntPtr.Zero, null, null, null, null) ? true : throw new Win32Exception();
    });

    /// <summary>
    /// Остановить и дождаться. Самозащиту основная служба снимает чуть позже, чем страж ответил на PIN, поэтому отказу
    /// первые секунды не верим.
    /// </summary>
    public static void Halt(string name, TimeSpan limit)
    {
        var until = Environment.TickCount64 + (long)limit.TotalMilliseconds;
        while (true)
        {
            try
            {
                With(name, Query | Stop, service =>
                {
                    if (!ControlService(service, 1, out _) && Marshal.GetLastPInvokeError() is var error and not NotActive)
                        throw new Win32Exception(error);
                    return Wait(service, 3, limit).State == Stopped ? true : throw new SetupException(SetupProblem.Service, $"{name} не остановилась");
                }, mayMiss: true);
                return;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode is AccessDenied or NoSuchControl or CannotNow && Environment.TickCount64 < until)
            {
                Thread.Sleep(200);
            }
            catch (Win32Exception ex)
            {
                throw new SetupException(SetupProblem.Service, $"{name}: {ex.Message}", ex.NativeErrorCode);
            }
        }
    }

    public static void Remove(string name, TimeSpan limit) => With(name, Query | Stop | Delete, service =>
    {
        if (!ControlService(service, 1, out _) && Marshal.GetLastPInvokeError() is var error and not NotActive)
            throw new Win32Exception(error);
        var stopped = Wait(service, 3, limit).State == Stopped;
        if (!DeleteService(service) && Marshal.GetLastPInvokeError() is var failed and not MarkedForDelete)
            throw new Win32Exception(failed);
        return stopped ? true : throw new TimeoutException($"{name} не остановилась");
    }, mayMiss: true);

    // Пока служба в промежуточном состоянии.
    private static Status Wait(IntPtr service, uint pending, TimeSpan limit)
    {
        var until = Environment.TickCount64 + (long)limit.TotalMilliseconds;
        while (true)
        {
            if (!QueryServiceStatus(service, out var status))
                throw new Win32Exception();
            if (status.State != pending || Environment.TickCount64 > until)
                return status;
            Thread.Sleep(50);
        }
    }

    private static T With<T>(string name, uint access, Func<IntPtr, T> work, bool mayMiss = false)
    {
        var manager = OpenSCManager(null, null, 1);
        if (manager == IntPtr.Zero)
            throw new Win32Exception();
        var service = OpenService(manager, name, access);
        var error = Marshal.GetLastPInvokeError();
        CloseServiceHandle(manager);
        if (service == IntPtr.Zero)
            return error == NotFound && mayMiss ? default! : throw new Win32Exception(error);
        try
        {
            return work(service);
        }
        finally
        {
            CloseServiceHandle(service);
        }
    }

    [DllImport("advapi32.dll", EntryPoint = "OpenSCManagerW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManager(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", EntryPoint = "OpenServiceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenService(IntPtr manager, string name, uint access);

    [DllImport("advapi32.dll", EntryPoint = "CreateServiceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateService(IntPtr manager, string name, string title, uint access, uint type, uint start, uint errorControl,
        string path, string? group, IntPtr tag, string? dependencies, string? account, string? password);

    [DllImport("advapi32.dll", EntryPoint = "ChangeServiceConfigW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig(IntPtr service, uint type, uint start, uint errorControl,
        string? path, string? group, IntPtr tag, string? dependencies, string? account, string? password, string? title);

    [DllImport("advapi32.dll", EntryPoint = "StartServiceW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartService(IntPtr service, int count, IntPtr arguments);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ControlService(IntPtr service, uint control, out Status status);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(IntPtr service, out Status status);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteService(IntPtr service);

    [DllImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
