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
/// Пускает только процесс, запущенный из указанного exe.
/// shortcut: проверяется только путь. До выпуска нужны подпись издателя и образ процесса (как в
/// prototype/Identity.cs), защита папки программы от записи и запуск окна с повышенными правами:
/// сейчас в приложение на уровне Medium можно внедриться и отправить решение от его имени.
/// </summary>
public sealed partial class ExePathClientVerifier(string expectedExePath) : IClientVerifier
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    private readonly string _expected = Path.GetFullPath(expectedExePath);

    public bool Verify(NamedPipeServerStream pipe)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid))
            return false;
        return TryGetImagePath((int)pid) is { } image && Matches(image);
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
