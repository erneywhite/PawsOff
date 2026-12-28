using System.ComponentModel;
using System.Runtime.InteropServices;

namespace PawsOff.Hosting;

/// <summary>
/// Просит Windows поднимать службу после падения. Служба ставит это сама при каждом запуске, поэтому
/// настройка возвращается, даже если её сняли.
/// </summary>
public static class ServiceRecovery
{
    private const uint Connect = 1, QueryConfig = 1, ChangeConfig = 2, StartAccess = 0x10;
    private const uint FailureActionsLevel = 2, FailureFlagLevel = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct FailureActions
    {
        public uint ResetSeconds;
        public IntPtr RebootMessage, Command;
        public uint Count;
        public IntPtr Actions;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RecoveryAction
    {
        public uint Type, DelayMilliseconds;
    }

    /// <summary>
    /// Для аварийной команды: если служба не работает, запустить её в режиме, где охрана не
    /// включается, а слушает только канал с ключом.
    /// </summary>
    public static void StartForRecovery(string service)
    {
        var manager = OpenSCManager(null, null, Connect);
        if (manager == IntPtr.Zero)
            throw new Win32Exception();
        var handle = OpenService(manager, service, StartAccess);
        var error = Marshal.GetLastPInvokeError();
        CloseServiceHandle(manager);
        if (handle == IntPtr.Zero)
            throw new Win32Exception(error);
        var started = StartService(handle, 1, [RecoverArgument]);
        error = Marshal.GetLastPInvokeError();
        CloseServiceHandle(handle);
        const int alreadyRunning = 1056;
        if (!started && error != alreadyRunning)
            throw new Win32Exception(error);
    }

    public const string RecoverArgument = "recover";

    /// <summary>Стоит ли служба в автозапуске. После аварийного выхода нет.</summary>
    public static bool StartsItself(string service) =>
        Microsoft.Win32.Registry.GetValue($@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\{service}", "Start", null) is 2;

    /// <summary>Запустить службу, если она стоит, хотя должна работать. Снятую с автозапуска не трогаем: её выключил человек.</summary>
    /// <returns>true, если пришлось запускать.</returns>
    public static bool StartIfStopped(string service)
    {
        if (!StartsItself(service))
            return false;
        var manager = OpenSCManager(null, null, Connect);
        var handle = OpenService(manager, service, StartAccess);
        CloseServiceHandle(manager);
        var started = handle != IntPtr.Zero && StartService(handle, 0, []);
        CloseServiceHandle(handle);
        return started;
    }

    /// <summary>После аварийного выхода служба сама больше не запускается.</summary>
    public static void DisableAutostart(string service)
    {
        const uint noChange = 0xFFFFFFFF, manual = 3;
        var manager = OpenSCManager(null, null, Connect);
        var handle = OpenService(manager, service, ChangeConfig);
        CloseServiceHandle(manager);
        var changed = handle != IntPtr.Zero
            && ChangeServiceConfig(handle, noChange, manual, noChange, null, null, IntPtr.Zero, null, null, null, null);
        var error = Marshal.GetLastPInvokeError();
        CloseServiceHandle(handle);
        if (!changed)
            throw new Win32Exception(error);
    }

    /// <summary>Кто и что может делать со службой.</summary>
    public static void SetAccess(string service, string sddl)
    {
        const uint writeDac = 0x40000, dacl = 4;
        var manager = OpenSCManager(null, null, Connect);
        var handle = OpenService(manager, service, writeDac);
        var error = Marshal.GetLastPInvokeError();
        CloseServiceHandle(manager);
        if (handle == IntPtr.Zero)
            throw new Win32Exception(error);
        var descriptor = new System.Security.AccessControl.RawSecurityDescriptor(sddl);
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        var set = SetServiceObjectSecurity(handle, dacl, bytes);
        error = Marshal.GetLastPInvokeError();
        CloseServiceHandle(handle);
        if (!set)
            throw new Win32Exception(error);
    }

    public static void Ensure(string service) => SetRestart(service, [500, 1000, 5000]);

    /// <summary>Не поднимать службу после падения, пока она сама не попросит об этом снова.</summary>
    public static void DisableRestart(string service) => SetRestart(service, []);

    private static void SetRestart(string service, uint[] delays)
    {
        var manager = OpenSCManager(null, null, Connect);
        if (manager == IntPtr.Zero)
            throw new Win32Exception();
        // Действие «перезапустить» требует права на запуск, одного права на настройку мало.
        var handle = OpenService(manager, service, QueryConfig | ChangeConfig | StartAccess);
        var error = Marshal.GetLastPInvokeError();
        CloseServiceHandle(manager);
        if (handle == IntPtr.Zero)
            throw new Win32Exception(error);
        var actions = Marshal.AllocHGlobal(3 * Marshal.SizeOf<RecoveryAction>());
        try
        {
            // Последнее действие повторяется сколько угодно раз.
            for (var i = 0; i < delays.Length; i++)
            {
                Marshal.StructureToPtr(new RecoveryAction { Type = 1, DelayMilliseconds = delays[i] },
                    actions + i * Marshal.SizeOf<RecoveryAction>(), false);
            }

            var config = new FailureActions { ResetSeconds = 3600, Count = (uint)delays.Length, Actions = actions };
            if (!ChangeServiceConfig2(handle, FailureActionsLevel, ref config))
                throw new Win32Exception();
            // И тогда, когда служба сама доложила об ошибке, а не только упала.
            var flag = 1;
            if (!ChangeServiceConfig2(handle, FailureFlagLevel, ref flag))
                throw new Win32Exception();
        }
        finally
        {
            Marshal.FreeHGlobal(actions);
            CloseServiceHandle(handle);
        }
    }

    [DllImport("advapi32.dll", EntryPoint = "OpenSCManagerW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManager(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", EntryPoint = "OpenServiceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenService(IntPtr manager, string name, uint access);

    [DllImport("advapi32.dll", EntryPoint = "StartServiceW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartService(
        IntPtr service, int count, [In, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] arguments);

    [DllImport("advapi32.dll", EntryPoint = "ChangeServiceConfigW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig(
        IntPtr service, uint type, uint start, uint errorControl, string? path, string? group, IntPtr tag,
        string? dependencies, string? account, string? password, string? displayName);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetServiceObjectSecurity(IntPtr service, uint information, byte[] descriptor);

    [DllImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    [DllImport("advapi32.dll", EntryPoint = "ChangeServiceConfig2W", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig2(IntPtr service, uint level, ref FailureActions info);

    [DllImport("advapi32.dll", EntryPoint = "ChangeServiceConfig2W", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig2(IntPtr service, uint level, ref int info);
}

public static class ServiceNames
{
    /// <summary>Журнал, поиск программ, окно.</summary>
    public const string Main = "PawsOff";

    /// <summary>Страж: папки, PIN, заморозка. Запускается первым, и основная служба от него зависит.</summary>
    public const string Guard = "PawsOff.Guard";

    /// <summary>Временная: проверяет ключ восстановления, когда свой страж не запускается. Заводит и убирает её установщик.</summary>
    public const string Repair = "PawsOff.Repair";
}
