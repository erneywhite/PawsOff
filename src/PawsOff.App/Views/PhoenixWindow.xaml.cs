using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using PawsOff.App.Backend;

namespace PawsOff.App.Views;

/// <summary>Что поменяю, чтобы закрыть вход в Phoenix, и зачем. До «Поменять» ничего не трогаем.</summary>
public partial class PhoenixWindow : Window
{
    public PhoenixWindow(IReadOnlyList<LaunchLine> lines)
    {
        InitializeComponent();
        var parts = new List<string>();
        if (lines.Any(l => l.Kind == LaunchKind.Autostart))
            parts.Add(Loc.T("Px_Autostart"));
        if (lines.Any(l => l.Kind == LaunchKind.Link))
            parts.Add(Loc.T("Px_Link"));
        if (lines.Count(l => l.Kind == LaunchKind.Shortcut) is > 0 and var count)
            parts.Add(Loc.F("Px_Shortcuts", count));
        Places.Text = parts.Count > 0 ? string.Join(", ", parts) : Loc.T("Px_Nowhere");
        if (lines.Count > 0)
            Places.ToolTip = string.Join('\n', lines.Select(l => l.Where));
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        NativeWindow.RoundCorners(new WindowInteropHelper(this).Handle);
    }

    private void OnOk(object sender, RoutedEventArgs e) => DialogResult = true;
    private void OnDrag(object sender, MouseButtonEventArgs e) => DragMove();
}
