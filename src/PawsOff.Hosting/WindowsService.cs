using System.Runtime.InteropServices;

namespace PawsOff.Hosting;

/// <summary>
/// Минимальная обвязка диспетчера служб Windows.
/// shortcut: пакета Microsoft.Extensions.Hosting.WindowsServices нет в локальном кеше, поэтому
/// свой P/Invoke. Когда пакет появится, заменить на него. Под настоящим диспетчером не проверено.
/// </summary>
public static class WindowsService
{
    private const uint OwnProcess = 0x10;
    private const uint Stopped = 1, StartPending = 2, StopPending = 3, Running = 4;
    private const uint AcceptStop = 0x1, AcceptShutdown = 0x4, AcceptPower = 0x40, AcceptSessions = 0x80;
    private const uint ControlStop = 1, ControlInterrogate = 4, ControlShutdown = 5, ControlPower = 13, ControlSession = 14, SessionLogon = 5, Suspending = 4, Resumed = 0x12;
    // Отключили экран или удалённый вход, вышли, заблокировали.
    private static readonly uint[] SessionLeft = [2, 4, 6, 7];

    [StructLayout(LayoutKind.Sequential)]
    private struct Status
    {
        public uint Type, State, Accepted, ExitCode, SpecificCode, CheckPoint, WaitHint;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TableEntry
    {
        public IntPtr Name;
        public IntPtr Main;
    }

    private delegate void ServiceMain(int argc, IntPtr argv);
    private delegate uint Handler(uint control, uint eventType, IntPtr eventData, IntPtr context);

    /// <param name="defense">Пока закрыта, остановку служба не принимает вовсе. Принять и отказать нельзя: Windows
    /// запоминает такую просьбу, и потом службу не остановить и после PIN. Выключению Windows это не мешает.</param>
    /// <param name="returned">Кто-то вошёл в Windows, или компьютер проснулся. После быстрого запуска это единственный
    /// признак, что его выключали: службы такое переживают. Не ждать.</param>
    /// <param name="left">Человек отошёл: сеанс заблокирован, отключён или закрыт. Без номера сеанса, если засыпает весь компьютер.
    /// Windows ждёт ответа, но долго работать здесь нельзя.</param>
    /// <returns>false, если процесс запущен не диспетчером служб.</returns>
    public static bool Run(string name, Func<string[], CancellationToken, Task> body, SelfDefense defense, Action<string>? returned = null, Action<int?, string>? left = null)
    {
        using var stop = new CancellationTokenSource();
        var handle = IntPtr.Zero;
        var gate = new Lock();
        var current = StartPending;

        void Report(uint state, uint exitCode = 0)
        {
            using var _ = gate.EnterScope();
            current = state;
            var status = new Status
            {
                Type = OwnProcess,
                State = state,
                Accepted = state != Running ? 0 : AcceptShutdown | (defense.Locked ? 0 : AcceptStop) | (returned is null ? 0 : AcceptSessions | AcceptPower),
                ExitCode = exitCode,
                WaitHint = state is StartPending or StopPending ? 20_000u : 0,
            };
            SetServiceStatus(handle, ref status);
        }

        defense.LockedChanged = () =>
        {
            using var _ = gate.EnterScope();
            if (current == Running)
                Report(Running);
        };

        Handler handler = (control, kind, data, _) =>
        {
            if (control == ControlSession)
            {
                if (kind == SessionLogon)
                    returned?.Invoke("кто-то вошёл в Windows");
                // WTSSESSION_NOTIFICATION: размер и номер сеанса.
                else if (SessionLeft.Contains(kind) && data != IntPtr.Zero)
                    left?.Invoke(Marshal.ReadInt32(data, 4), kind switch { 6 => "из Windows вышли", 7 => "экран заблокирован", _ => "сеанс отключён" });
                return 0;
            }

            if (control == ControlPower)
            {
                if (kind == Resumed)
                    returned?.Invoke("компьютер проснулся");
                else if (kind == Suspending)
                    left?.Invoke(null, "компьютер засыпает");
                return 0;
            }

            if (control is ControlStop or ControlShutdown)
            {
                Report(StopPending);
                stop.Cancel();
                return 0;
            }

            return control == ControlInterrogate ? 0u : 120u; // ERROR_CALL_NOT_IMPLEMENTED
        };

        ServiceMain main = (argc, argv) =>
        {
            handle = RegisterServiceCtrlHandlerEx(name, handler, IntPtr.Zero);
            if (handle == IntPtr.Zero)
                return;
            Report(StartPending);
            var exitCode = 0u;
            try
            {
                // Первым идёт имя службы, дальше то, с чем её запустили.
                var arguments = Enumerable.Range(1, Math.Max(0, argc - 1))
                    .Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size)) ?? "").ToArray();
                var task = body(arguments, stop.Token);
                Report(Running);
                task.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception)
            {
                exitCode = 1064; // ERROR_EXCEPTION_IN_SERVICE
            }

            Report(Stopped, exitCode);
        };

        var namePointer = Marshal.StringToHGlobalUni(name);
        try
        {
            TableEntry[] table =
            [
                new() { Name = namePointer, Main = Marshal.GetFunctionPointerForDelegate(main) },
                default,
            ];
            var started = StartServiceCtrlDispatcher(table);
            GC.KeepAlive(main);
            GC.KeepAlive(handler);
            return started;
        }
        finally
        {
            Marshal.FreeHGlobal(namePointer);
        }
    }

    [DllImport("advapi32.dll", EntryPoint = "StartServiceCtrlDispatcherW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceCtrlDispatcher([In] TableEntry[] table);

    [DllImport("advapi32.dll", EntryPoint = "RegisterServiceCtrlHandlerExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr RegisterServiceCtrlHandlerEx(string name, Handler handler, IntPtr context);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetServiceStatus(IntPtr handle, ref Status status);
}
