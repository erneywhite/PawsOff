using System.Drawing;
using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;

namespace PawsOff.App;

public sealed class TrayIcon : IDisposable
{
    private readonly Icon _calm = Load("icon.ico");
    private readonly Icon _alert = Load("icon-alert.ico");
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ContextMenuStrip _menu = new();

    public TrayIcon(Action open, Action? demoEvent, Action? exit)
    {
        // Когда Проводник перезапускается, он просит вернуть значки. Окну с полными правами Windows это
        // сообщение не отдаёт, если его не разрешить.
        ChangeWindowMessageFilter(RegisterWindowMessage("TaskbarCreated"), 1);
        _menu.Items.Add(Loc.T("Tray_Open"), null, (_, _) => open());
        if (demoEvent is not null)
            _menu.Items.Add(Loc.T("Tray_DemoEvent"), null, (_, _) => demoEvent());
        if (exit is not null)
            _menu.Items.Add(Loc.T("Tray_Exit"), null, (_, _) => exit());

        _icon = new Forms.NotifyIcon
        {
            Icon = _calm,
            Text = Loc.T("Tray_Tooltip"),
            ContextMenuStrip = _menu,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => open();
    }

    public void SetAlert(bool alert)
    {
        _icon.Icon = alert ? _alert : _calm;
        _icon.Text = Loc.T(alert ? "Tray_TooltipAlert" : "Tray_Tooltip");
    }

    public void ShowBalloon(string text) =>
        _icon.ShowBalloonTip(5000, Loc.T("AppName"), text, Forms.ToolTipIcon.Warning);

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
    }
}
