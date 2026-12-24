using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using PawsOff.App.ViewModels;
using PawsOff.Core.Catalog;

namespace PawsOff.App.Views;

/// <summary>«О программе»: версия, база, чужие лицензии и ссылки.</summary>
public partial class AboutWindow : Window
{
    private const string GitHubPage = "https://github.com/erneywhite/PawsOff", CoffeePage = "https://ko-fi.com/erneywhite";
    // Эту строку и ссылку лицензия WinFsp требует показывать в программе.
    private const string WinFsp = "WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos\ngithub.com/winfsp/winfsp";
    private bool _licenses;

    public static string AppVersion => typeof(AboutWindow).Assembly.GetName().Version?.ToString(3) ?? "";
    public static string BaseDate(string format) => ProgramCatalog.Date.ToString(format, Loc.Culture);

    public AboutWindow()
    {
        InitializeComponent();
        Version.Text = Loc.F("About_Version", AppVersion);
        Fill();
    }

    private void Fill()
    {
        const string font = "SIL Open Font License 1.1";
        Facts.ItemsSource = _licenses
            ? new Fact[]
            {
                new("WinFsp", Loc.T("About_WinFsp") + "\n" + WinFsp),
                new("Onest", font), new("Unbounded", font), new("IBM Plex Mono", font),
            }
            : [
                new(Loc.T("About_Author"), "Erney White"),
                new(Loc.T("About_Base"), Loc.F("About_BaseValue", BaseDate("d MMMM yyyy"), ProgramCatalog.Load().Count)),
                new(Loc.T("About_Locks"), Loc.T("About_LocksValue") + "\n" + WinFsp),
                new(Loc.T("About_Bug"), Loc.T("About_BugValue")),
            ];
        Licenses.Content = Loc.T(_licenses ? "About_Back" : "About_Licenses");
        GitHub.Visibility = Coffee.Visibility = _licenses ? Visibility.Collapsed : Visibility.Visible;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        NativeWindow.RoundCorners(new WindowInteropHelper(this).Handle);
    }

    private void OnDrag(object sender, MouseButtonEventArgs e) => DragMove();
    private void OnClose(object sender, RoutedEventArgs e) => Close();
    private void OnGitHub(object sender, RoutedEventArgs e) => Open(GitHubPage);
    private void OnCoffee(object sender, RoutedEventArgs e) => Open(CoffeePage);

    private void OnLicenses(object sender, RoutedEventArgs e)
    {
        _licenses = !_licenses;
        Fill();
    }

    // Через Проводник: если у нас полные права, браузер их не унаследует.
    private void Open(string address)
    {
        try
        {
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            Process.Start(new ProcessStartInfo(explorer, $"\"{address}\"") { UseShellExecute = false })?.Dispose();
        }
        catch (Win32Exception)
        {
            Problem.Text = Loc.F("About_LinkFailed", address);
            Problem.Visibility = Visibility.Visible;
        }
    }
}
