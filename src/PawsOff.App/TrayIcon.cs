using System.Drawing;
using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;

namespace PawsOff.App;

public sealed class TrayIcon : IDisposable
{
    private readonly Icon _calm = Load("icon.ico");
    private readonly Icon _alert = Load("icon-alert.ico");
    private readonly Icon _down = DrawDown();
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ContextMenuStrip _menu = new();

    /// <param name="safeText">Что предложить о сейфе; null, если нечего.</param>
    public TrayIcon(Action open, Action? demoEvent, Action exit, Func<string?> safeText, Action safe)
    {
        // Когда Проводник перезапускается, он просит вернуть значки. Окну с полными правами Windows это
        // сообщение не отдаёт, если его не разрешить.
        ChangeWindowMessageFilter(RegisterWindowMessage("TaskbarCreated"), 1);
        _menu.Items.Add(Loc.T("Tray_Open"), null, (_, _) => open());
        var safeItem = _menu.Items.Add("", null, (_, _) => safe());
        // Надпись зависит от времени закрытия, поэтому пишем её, когда меню открывают.
        _menu.Opening += (_, _) =>
        {
            var text = safeText();
            safeItem.Text = text;
            safeItem.Available = text is not null;
        };
        if (demoEvent is not null)
            _menu.Items.Add(Loc.T("Tray_DemoEvent"), null, (_, _) => demoEvent());
        _menu.Items.Add(Loc.T("Tray_Exit"), null, (_, _) => exit());

        _icon = new Forms.NotifyIcon
        {
            Icon = _calm,
            Text = Loc.T("AppName"),
            ContextMenuStrip = _menu,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => open();
    }

    /// <param name="down">Охраны нет и сама она не починилась.</param>
    public void SetState(bool alert, bool down, string text)
    {
        _icon.Icon = alert ? _alert : down ? _down : _calm;
        // Длиннее Windows не покажет, а .NET на этом падает.
        _icon.Text = text.Length > 127 ? text[..127] : text;
    }

    private static Icon Load(string name)
    {
        using var stream = typeof(TrayIcon).Assembly.GetManifestResourceStream(name)!;
        return new Icon(stream, Forms.SystemInformation.SmallIconSize);
    }

    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeWindowMessageFilter(uint message, uint action);

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
        _calm.Dispose();
        _alert.Dispose();
        _down.Dispose();
    }

    // Тот же квадрат с лапой, но пустой внутри: красная рамка. Файла нет: цвет зависит от панели задач, светлая она или тёмная.
    private static Icon DrawDown()
    {
        var side = Forms.SystemInformation.SmallIconSize.Width;
        var light = Microsoft.Win32.Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0) is 1;
        var png = Views.StateMark.DrawDown(side, light);
        // Значок из одной картинки PNG: заголовок 6 байт, запись о картинке 16, дальше сама картинка.
        using var file = new MemoryStream();
        using (var w = new BinaryWriter(file, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write((short)0);
            w.Write((short)1);
            w.Write((short)1);
            w.Write((byte)side);
            w.Write((byte)side);
            w.Write((short)0);
            w.Write((short)1);
            w.Write((short)32);
            w.Write(png.Length);
            w.Write(22);
            w.Write(png);
        }

        file.Position = 0;
        return new Icon(file, side, side);
    }
}
