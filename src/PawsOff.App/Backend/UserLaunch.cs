using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PawsOff.App.Backend;

/// <summary>
/// Запуск программ человека с его обычными правами. У нашего окна права полные, и потомок получил бы их же, а
/// exe в профиле может подменить кто угодно: так чужой код стал бы администратором без вопроса Windows.
/// </summary>
public static class UserLaunch
{
    private const uint Query = 0x8, Duplicate = 0x2, Assign = 0x1, AdjustDefault = 0x80, AdjustSession = 0x100, NoWindow = 0x08000000;

    /// <param name="hidden">Не показывать окно консоли.</param>
    public static bool Start(string exe, string arguments, bool hidden = false)
    {
        try
        {
            if (IsElevated(Process.GetCurrentProcess().SafeHandle) != true)
            {
                using var process = Process.Start(new ProcessStartInfo(exe, arguments) { UseShellExecute = false, CreateNoWindow = hidden, WorkingDirectory = Path.GetDirectoryName(exe) });
                return true;
            }

            return StartAsShell(exe, arguments, hidden);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    // Права берём у Проводника: он работает от имени человека и без повышения.
    private static bool StartAsShell(string exe, string arguments, bool hidden)
    {
        if (GetShellWindow() is var window && window == IntPtr.Zero || GetWindowThreadProcessId(window, out var pid) == 0)
            return false;
        using var shell = OpenProcess(0x1000, false, pid);
        if (shell.IsInvalid || !OpenProcessToken(shell, Duplicate | Query, out var token))
            return false;
        using (token)
        {
            // Без UAC полные права у всех, и у Проводника тоже: разницы нет, повышать нечего.
            if (!DuplicateTokenEx(token, Query | Duplicate | Assign | AdjustDefault | AdjustSession, IntPtr.Zero, 2, 1, out var primary))
                return false;
            using (primary)
            {
                var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = @"winsta0\default" };
                if (!CreateProcessWithToken(primary, 0, exe, new StringBuilder($"\"{exe}\" {arguments}".TrimEnd()), hidden ? NoWindow : 0, IntPtr.Zero, Path.GetDirectoryName(exe), ref startup, out var info))
                    return false;
                CloseHandle(info.Thread);
                CloseHandle(info.Process);
                return true;
            }
        }
    }

    internal static bool? IsElevated(SafeProcessHandle process)
    {
        const int elevation = 20;
        if (!OpenProcessToken(process, Query, out var token))
            return null;
        using (token)
            return GetTokenInformation(token, elevation, out var value, sizeof(int), out _) ? value != 0 : null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved, Desktop, Title;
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

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern int GetWindowThreadProcessId(IntPtr window, out int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(int access, bool inherit, int pid);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int what, out int value, int size, out int needed);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(SafeAccessTokenHandle token, uint access, IntPtr attributes, int level, int type, out SafeAccessTokenHandle result);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateProcessWithTokenW")]
    private static extern bool CreateProcessWithToken(SafeAccessTokenHandle token, int logon, string application, StringBuilder commandLine,
        uint flags, IntPtr environment, string? directory, ref StartupInfo startup, out ProcessInformation info);
}
