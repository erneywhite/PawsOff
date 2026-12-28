using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using PawsOff.Hosting;

namespace PawsOff.Setup;

/// <summary>Завести, запустить и убрать службу Windows.</summary>
public static class ServiceControl
{
    private const uint AllAccess = 0xF01FF, ManagerAccess = 0x0003, Delete = 0x10000, Change = 0x2, Query = 0x4, Start = 0x10, Stop = 0x20;
    private const int AccessDenied = 5, NoSuchControl = 1052, NoAnswer = 1053, CannotNow = 1061, NotFound = 1060, AlreadyRunning = 1056, NotActive = 1062, MarkedForDelete = 1072;
    private const uint Stopped = 1, StartPending = 2, StopPending = 3, Running = 4;
    private const int DeafAfter = 10_000;

    [StructLayout(LayoutKind.Sequential)]
    private struct Status
    {
        public uint Type, State, Accepted, ExitCode, ServiceCode, CheckPoint, WaitHint;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessStatus
    {
        public Status Service;
        public uint ProcessId, Flags;
    }

    public static bool Exists(string name) => With(name, Query, _ => true, mayMiss: true);

    public static void Create(string name, string title, string exe, string? dependsOn, string arguments = "", bool auto = true)
    {
        const uint ownProcess = 0x10, atBoot = 2, onDemand = 3, normalError = 1;
        var manager = OpenSCManager(null, null, ManagerAccess);
        if (manager == IntPtr.Zero)
            throw new Win32Exception();
        // Только что удалённая служба числится, пока её кто-то держит, например открытое окно «Службы».
        var (handle, error) = (IntPtr.Zero, 0);
        for (var i = 0; i < 20; i++)
        {
            handle = CreateService(manager, name, title, AllAccess, ownProcess, auto ? atBoot : onDemand, normalError, $"\"{exe}\" {arguments}".TrimEnd(), null, IntPtr.Zero,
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

    /// <summary>Записать службе заново автозапуск, путь и зависимость. Автозапуск снимает аварийный выход, остальное могло испортиться.</summary>
    public static void Restore(string name, string exe, string? dependsOn) => With(name, Change, service =>
    {
        const uint same = 0xFFFFFFFF, auto = 2;
        return ChangeServiceConfig(service, same, auto, same, $"\"{exe}\"", null, IntPtr.Zero, dependsOn is null ? null : dependsOn + "\0", null, null, null) ? true : throw new Win32Exception();
    });

    /// <summary>
    /// Остановить и дождаться. Самозащиту основная служба снимает чуть позже, чем страж ответил на PIN, поэтому отказу
    /// первые секунды не верим. Зависшая служба на просьбу не ответит никогда (Windows ждёт её полминуты и сдаётся:
    /// <see cref="NoAnswer"/>, а потом твердит <see cref="CannotNow"/>), а запертая не принимает её вовсе: такую
    /// завершаем. Без разрешения сюда не дойти: пока служба заперта, Windows не даст нам и открыть её.
    /// </summary>
    public static void Halt(string name, TimeSpan limit)
    {
        var start = Environment.TickCount64;
        while (true)
        {
            // Одно время на весь круг: иначе срок мог бы выйти между решениями «ещё рано силой» и «просить уже поздно».
            var waited = Environment.TickCount64 - start;
            try
            {
                With(name, Query | Stop | Change | Start, service =>
                {
                    var error = ControlService(service, 1, out _) ? 0 : Marshal.GetLastPInvokeError();
                    if (error != 0 && !MayForce(error, waited, limit))
                        throw new Win32Exception(error);
                    // Не приняла просьбу и осталась Running, или приняла и не закончила.
                    if (Wait(service, StopPending, error == CannotNow ? TimeSpan.Zero : limit).State != Stopped)
                        Kill(name, service);
                    return true;
                }, mayMiss: true);
                return;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode is AccessDenied or NoSuchControl or CannotNow && waited < limit.TotalMilliseconds)
            {
                Thread.Sleep(200);
            }
            catch (Win32Exception ex)
            {
                throw new SetupException(SetupProblem.Service, $"{name}: {ex.Message}", ex.NativeErrorCode);
            }
        }
    }

    /// <summary>Просить больше незачем: ждём остановки, а не дождёмся, завершим сами.</summary>
    /// <param name="waited">Сколько уже просим, мс.</param>
    internal static bool MayForce(int error, long waited, TimeSpan limit) => error switch
    {
        NotActive or NoAnswer => true,
        NoSuchControl => waited >= DeafAfter,
        // Может, она ещё запускается: даём весь срок.
        CannotNow => waited >= limit.TotalMilliseconds,
        _ => false,
    };

    public static void Remove(string name, TimeSpan limit) => With(name, Query | Stop | Delete, service =>
    {
        if (!ControlService(service, 1, out _) && Marshal.GetLastPInvokeError() is var error and not NotActive)
            throw new Win32Exception(error);
        var stopped = Wait(service, 3, limit).State == Stopped;
        if (!DeleteService(service) && Marshal.GetLastPInvokeError() is var failed and not MarkedForDelete)
            throw new Win32Exception(failed);
        return stopped ? true : throw new TimeoutException($"{name} не остановилась");
    }, mayMiss: true);

    private static void Kill(string name, IntPtr service)
    {
        // Иначе Windows подняла бы её снова, пока мы меняем файлы. Служба вернёт это сама, когда запустится.
        ServiceRecovery.DisableRestart(name);
        if (!QueryServiceStatusEx(service, 0, out var status, Marshal.SizeOf<ProcessStatus>(), out _))
            throw new Win32Exception();
        if (status.ProcessId != 0)
        {
            Process.EnterDebugMode();
            try
            {
                using var process = Process.GetProcessById((int)status.ProcessId);
                process.Kill();
            }
            catch (ArgumentException)
            {
                // Вышла сама.
            }
        }

        for (var until = Environment.TickCount64 + 10_000; Wait(service, Running, TimeSpan.FromSeconds(1)).State != Stopped; Thread.Sleep(50))
        {
            if (Environment.TickCount64 > until)
                throw new SetupException(SetupProblem.Service, $"{name} не остановилась");
        }
    }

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
    private static extern bool QueryServiceStatusEx(IntPtr service, int level, out ProcessStatus status, int size, out int needed);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteService(IntPtr service);

    [DllImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
