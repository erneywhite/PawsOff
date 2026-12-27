using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PawsOff.Ipc;

/// <summary>Чьё окно на другом конце: программы ищем у этого пользователя.</summary>
public static class ClientUser
{
    /// <returns>SID или null, если окно уже закрылось.</returns>
    public static string? Sid(NamedPipeServerStream pipe)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid))
            return null;
        using var process = OpenProcess(0x1000, false, (int)pid);
        if (process.IsInvalid || !OpenProcessToken(process, 0x8, out var token))
            return null;
        using (token)
        using (var user = new WindowsIdentity(token.DangerousGetHandle()))
            return user.User?.Value;
    }

    /// <summary>Сеанс Windows, в котором открыто окно.</summary>
    public static int? Session(NamedPipeServerStream pipe) =>
        GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) && ProcessIdToSessionId((int)pid, out var session) ? session : null;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(int pid, out int session);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
}

/// <summary>Время запуска процесса. Вместе с номером узнаёт его точно: сам номер Windows раздаёт повторно.</summary>
public static class ProcessClock
{
    /// <returns>null, если процесса нет или Windows не говорит.</returns>
    public static DateTimeOffset? Of(int pid)
    {
        using var process = OpenProcess(0x1000, false, pid);
        return process.IsInvalid ? null : Of(process);
    }

    public static DateTimeOffset? Of(SafeProcessHandle process) =>
        GetProcessTimes(process, out var created, out _, out _, out _) ? DateTimeOffset.FromFileTime(created) : null;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);
}

/// <summary>Решает, наше ли приложение на другом конце канала.</summary>
public interface IClientVerifier
{
    bool Verify(NamedPipeServerStream pipe);
}

/// <summary>
/// Пускает только процесс, запущенный из указанного exe, а если задан <paramref name="isOurs"/>, то ещё
/// и запущенный самой службой: в копию, которую открыла чужая программа, та может внедриться.
/// shortcut: файл проверяется только по пути, подпись издателя добавить вместе с установщиком.
/// </summary>
/// <param name="elevated">
/// Только с правами администратора. Для установщика: его exe может запустить и обычная программа, а потом внедриться в него.
/// </param>
public sealed partial class ExePathClientVerifier(string expectedExePath, Func<int, bool>? isOurs = null, bool elevated = false) : IClientVerifier
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    private readonly string _expected = Path.GetFullPath(expectedExePath);

    public bool Verify(NamedPipeServerStream pipe)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid))
            return false;
        return TryGetImagePath((int)pid) is { } image && Matches(image) && (isOurs is null || isOurs((int)pid)) && (!elevated || IsElevated((int)pid));
    }

    public static bool IsElevated(int pid)
    {
        using var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process.IsInvalid || !OpenProcessToken(process, 0x8, out var token))
            return false;
        using (token)
            return GetTokenInformation(token, 20, out var value, sizeof(int), out _) && value != 0;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, out int value, int size, out int needed);

    public bool Matches(string imagePath) =>
        string.Equals(Path.GetFullPath(imagePath), _expected, StringComparison.OrdinalIgnoreCase);

    public static string? TryGetImagePath(int pid)
    {
        using var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process.IsInvalid)
            return null;
        var buffer = new char[32768];
        var size = buffer.Length;
        return QueryFullProcessImageName(process, 0, buffer, ref size) ? new string(buffer, 0, size) : null;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "QueryFullProcessImageNameW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, [Out] char[] name, ref int size);
}
