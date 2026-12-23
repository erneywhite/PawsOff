using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PawsOff.Ipc;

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
public sealed partial class ExePathClientVerifier(string expectedExePath, Func<int, bool>? isOurs = null) : IClientVerifier
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    private readonly string _expected = Path.GetFullPath(expectedExePath);

    public bool Verify(NamedPipeServerStream pipe)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid))
            return false;
        return TryGetImagePath((int)pid) is { } image && Matches(image) && (isOurs is null || isOurs((int)pid));
    }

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
