using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace PawsOff.App;

/// <summary>
/// Запуск с ярлыка, когда окно уже держит служба: вторая копия просит его открыться и закрывается.
/// Просьбу может послать любая программа, поэтому она умеет только показать главное окно или вопрос: о PIN сейфа, о том,
/// убирать ли в него файлы и что с ними сделать перед удалением программы.
/// </summary>
public static class OpenRequest
{
    private const string WindowName = "PawsOff.OpenRequest";
    private static readonly IntPtr Safe = 1, Leave = 2;
    private const int CopyData = 0x4A, MostBytes = 8 << 20;
    private static readonly uint Message = RegisterWindowMessage(WindowName);

    public static HwndSource Listen(Action open, Action openSafe, Action leaveSafe, Action<IReadOnlyList<string>> files)
    {
        // Обычное скрытое окно: чисто служебные (HWND_MESSAGE) FindWindow без родителя не видит.
        var source = new HwndSource(new HwndSourceParameters(WindowName) { WindowStyle = 0, Width = 0, Height = 0 });
        source.AddHook((IntPtr _, int message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if ((uint)message == Message)
            {
                handled = true;
                (wParam == Safe ? openSafe : wParam == Leave ? leaveSafe : open)();
            }
            else if (message == CopyData)
            {
                handled = true;
                if (Read(lParam) is { Length: > 0 } list)
                    files(list);
                return 1;
            }

            return IntPtr.Zero;
        });
        // Окно с полными правами по умолчанию не получает сообщений от обычных программ.
        ChangeWindowMessageFilterEx(source.Handle, Message, 1, IntPtr.Zero);
        ChangeWindowMessageFilterEx(source.Handle, CopyData, 1, IntPtr.Zero);
        return source;
    }

    public static bool Send(bool safe = false, bool leave = false)
    {
        var window = FindWindow(null, WindowName);
        if (window == IntPtr.Zero)
            return false;
        _ = GetWindowThreadProcessId(window, out var pid);
        AllowSetForegroundWindow(pid);
        return PostMessage(window, Message, leave ? Leave : safe ? Safe : IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Отдать окну список файлов для сейфа.</summary>
    public static bool Send(IReadOnlyList<string> files)
    {
        var window = FindWindow(null, WindowName);
        var text = string.Join('\0', files);
        if (window == IntPtr.Zero || text.Length * 2 > MostBytes)
            return false;
        _ = GetWindowThreadProcessId(window, out var pid);
        AllowSetForegroundWindow(pid);
        var data = new CopyDataStruct { Id = (nint)Message, Size = text.Length * 2, Data = Marshal.StringToHGlobalUni(text) };
        try
        {
            return SendMessageTimeout(window, CopyData, IntPtr.Zero, ref data, 2, 5000, out var taken) != IntPtr.Zero && taken != IntPtr.Zero;
        }
        finally
        {
            Marshal.FreeHGlobal(data.Data);
        }
    }

    private static string[] Read(IntPtr at)
    {
        var data = Marshal.PtrToStructure<CopyDataStruct>(at);
        return data.Id != (nint)Message || data.Size is <= 0 or > MostBytes || data.Data == IntPtr.Zero ? []
            : [.. Marshal.PtrToStringUni(data.Data, data.Size / 2).Split('\0', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CopyDataStruct
    {
        public nint Id;
        public int Size;
        public IntPtr Data;
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, ref CopyDataStruct data, uint flags, uint wait, out IntPtr result);

    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeWindowMessageFilterEx(IntPtr window, uint message, uint action, IntPtr info);

    [DllImport("user32.dll", EntryPoint = "FindWindowW", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? className, string name);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int pid);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
