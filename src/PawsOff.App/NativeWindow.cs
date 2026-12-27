using System.Runtime.InteropServices;

namespace PawsOff.App;

/// <summary>То, чего нет в WPF: запрет захвата окна и проверка, не перекрыто ли оно.</summary>
public static class NativeWindow
{
    private const uint ExcludeFromCapture = 0x11;
    private const uint Previous = 3; // GW_HWNDPREV: окно выше по порядку
    private const int ExtendedStyle = -20;
    private const long Layered = 0x00080000, ClickThrough = 0x00000020;
    private const uint Cloaked = 14, FrameBounds = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    public static bool HideFromCapture(IntPtr window) => SetWindowDisplayAffinity(window, ExcludeFromCapture);

    public static bool ShowToCapture(IntPtr window) => SetWindowDisplayAffinity(window, 0);

    /// <summary>Попросить Windows не выключаться и показать почему; null, когда уже можно.</summary>
    public static void BlockShutdown(IntPtr window, string? why)
    {
        if (window == IntPtr.Zero)
            return;
        _ = why is null ? ShutdownBlockReasonDestroy(window) : ShutdownBlockReasonCreate(window, why);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShutdownBlockReasonCreate(IntPtr window, string reason);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShutdownBlockReasonDestroy(IntPtr window);

    /// <summary>Скруглить углы окна без рамки. До Windows 11 ничего не делает.</summary>
    public static void RoundCorners(IntPtr window)
    {
        var round = 2;
        _ = DwmSetWindowAttribute(window, 33, ref round, sizeof(int));
    }

    /// <summary>Клавиши сейчас идут этому окну.</summary>
    public static bool IsInFront(IntPtr window) => GetForegroundWindow() == window;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    /// <summary>
    /// Есть ли поверх окна чужое видимое окно.
    /// shortcut: прозрачные для мыши оверлеи (видеокарты, игр) не считаются, иначе кнопка не
    /// включилась бы никогда; поддельную подсказку таким оверлеем это не ловит.
    /// </summary>
    public static bool IsObscured(IntPtr window)
    {
        if (!IsWindowVisible(window) || IsIconic(window))
            return true;
        var own = Bounds(window);
        _ = GetWindowThreadProcessId(window, out var ownPid);

        var above = window;
        for (var i = 0; i < 10_000 && (above = GetWindow(above, Previous)) != IntPtr.Zero; i++)
        {
            if (!IsWindowVisible(above) || IsIconic(above))
                continue;
            _ = GetWindowThreadProcessId(above, out var pid);
            if (pid == ownPid)
                continue;
            if (DwmGetWindowAttribute(above, Cloaked, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                continue;
            var style = (long)GetWindowLongPtr(above, ExtendedStyle);
            if ((style & (Layered | ClickThrough)) == (Layered | ClickThrough))
                continue;
            var other = Bounds(above);
            if (other.Left < own.Right && other.Right > own.Left && other.Top < own.Bottom && other.Bottom > own.Top)
                return true;
        }

        return false;
    }

    // Рамка без невидимых полей изменения размера, которые Windows добавляет окнам.
    private static Rect Bounds(IntPtr window)
    {
        if (DwmGetWindowAttribute(window, FrameBounds, out Rect frame, Marshal.SizeOf<Rect>()) != 0)
            GetWindowRect(window, out frame);
        return frame;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out Rect rect);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, uint attribute, ref int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, uint attribute, out int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, uint attribute, out Rect value, int size);

    /// <summary>Окно не забирает фокус даже по щелчку и не видно в Alt+Tab.</summary>
    public static void NeverActivate(IntPtr window)
    {
        const long noActivate = 0x08000000, toolWindow = 0x00000080;
        SetWindowLongPtr(window, ExtendedStyle, (IntPtr)((long)GetWindowLongPtr(window, ExtendedStyle) | noActivate | toolWindow));
    }

    /// <summary>На экране игра или показ во весь экран, либо компьютер заблокирован.</summary>
    public static bool IsScreenBusy()
    {
        const int notPresent = 1, presentation = 4;
        return SHQueryUserNotificationState(out var state) == 0 && state is >= notPresent and <= presentation;
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);

    /// <summary>Просит Проводник заново взять значок папки.</summary>
    public static void RefreshFolder(string path)
    {
        const int updateItem = 0x2000, pathText = 5;
        SHChangeNotify(updateItem, pathText, path, IntPtr.Zero);
    }

    [DllImport("shell32", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(int change, int flags, string item, IntPtr other);
}
