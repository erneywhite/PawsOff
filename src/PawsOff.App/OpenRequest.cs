using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace PawsOff.App;

/// <summary>
/// Запуск с ярлыка, когда окно уже держит служба: вторая копия просит его открыться и закрывается.
/// Просьбу может послать любая программа, поэтому она умеет только показать главное окно или вопрос о PIN сейфа.
/// </summary>
public static class OpenRequest
{
    private const string WindowName = "PawsOff.OpenRequest";
    private static readonly IntPtr Safe = 1;
    private static readonly uint Message = RegisterWindowMessage(WindowName);

    public static HwndSource Listen(Action open, Action openSafe)
    {
        // Обычное скрытое окно: чисто служебные (HWND_MESSAGE) FindWindow без родителя не видит.
        var source = new HwndSource(new HwndSourceParameters(WindowName) { WindowStyle = 0, Width = 0, Height = 0 });
        source.AddHook((IntPtr _, int message, IntPtr wParam, IntPtr _, ref bool handled) =>
        {
            if ((uint)message == Message)
            {
                handled = true;
                (wParam == Safe ? openSafe : open)();
            }

            return IntPtr.Zero;
        });
        // Окно с полными правами по умолчанию не получает сообщений от обычных программ.
        ChangeWindowMessageFilterEx(source.Handle, Message, 1, IntPtr.Zero);
        return source;
    }

    public static bool Send(bool safe = false)
    {
        var window = FindWindow(null, WindowName);
        if (window == IntPtr.Zero)
            return false;
        _ = GetWindowThreadProcessId(window, out var pid);
        AllowSetForegroundWindow(pid);
        return PostMessage(window, Message, safe ? Safe : IntPtr.Zero, IntPtr.Zero);
    }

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
