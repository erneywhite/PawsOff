using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using PawsOff.App.Backend;
using PawsOff.App.ViewModels;
using PawsOff.App.Views;
using PawsOff.Core;

namespace PawsOff.App;

public partial class App : Application
{
    private readonly DateTimeOffset _startedAt = DateTimeOffset.Now;
    private readonly HashSet<Guid> _announced = [];
    private Mutex? _instance;
    private System.Windows.Interop.HwndSource? _openRequests;
    private IGuardClient? _client;
    private MainViewModel? _main;
    private AlertViewModel? _alerts;
    private MainWindow? _mainWindow;
    private AlertWindow? _alertWindow;
    private TrayIcon? _tray;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var options = AppOptions.Parse(e.Args);

        // Окно от службы на мьютекс не смотрит: его имя мог занять кто угодно, и окно не открылось бы никогда.
        if (!options.FromService)
        {
            _instance = new Mutex(true, options.Demo ? @"Local\PawsOff.App.Demo" : @"Local\PawsOff.App", out var first);
            if (!first || (!options.Demo && OpenRequest.Send()))
            {
                Shutdown();
                return;
            }
        }

        // Демонстрация ничего не оставляет в профиле пользователя.
        var directory = options.Demo
            ? Path.Combine(Path.GetTempPath(), "PawsOff-demo")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PawsOff");
        var settingsPath = Path.Combine(directory, "app.json");
        var settings = SettingsFile.Load<AppSettings>(settingsPath);
        Loc.Use(settings.Language);
        UseTheme(settings.Theme);

        _client = options.Demo
            ? new LocalGuardClient(directory, options.DemoInterval)
            : new PipeGuardClient(options.PipeName, options.RequireSystemServer);

        _main = new MainViewModel(
            options.Demo,
            settings,
            s => SettingsFile.Save(settingsPath, s),
            entry => _alerts!.Reopen(entry),
            Environment.UserName, Environment.MachineName);
        _main.ThemeChanged += UseTheme;
        _alerts = new AlertViewModel(_client.DecideAsync, _main.Text);
        _alerts.QueueChanged += SyncAlertWindow;

        _tray = new TrayIcon(
            ShowMainWindow,
            _client is LocalGuardClient demo ? () => Task.Run(demo.Emit) : null,
            // Из окна службы выйти пока нельзя, она откроет его снова. Выход появится вместе с PIN.
            options.FromService ? null : Quit);

        _client.ConnectionChanged += connected => Post(() =>
        {
            _main.SetConnected(connected);
            UpdateTray();
        });
        _client.SnapshotStarted += (programs, guard) => Post(() =>
        {
            _alerts.Clear();
            _main.Reset(programs, guard);
            UpdateTray();
        });
        _client.ProgramChanged += program => Post(() =>
        {
            _main.UpdateProgram(program);
            UpdateTray();
        });
        _client.EventChanged += entry => Post(() => OnEvent(entry));
        _client.Start();
        if (options.FromService)
            _openRequests = OpenRequest.Listen(ShowMainWindow);
        else
            ShowMainWindow();
    }

    // Цвета лежат первым словарём, окна берут их через DynamicResource и перекрашиваются сразу.
    // shortcut: при «Как в Windows» смена темы системы подхватится после перезапуска программы.
    private void UseTheme(string theme)
    {
        var light = theme == "light" || (theme == "auto" && Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 0) is 1);
        Resources.MergedDictionaries[0] = new ResourceDictionary
        {
            Source = new Uri($"/PawsOff.App;component/Look.{(light ? "Light" : "Dark")}.xaml", UriKind.Relative),
        };
    }

    private void Quit()
    {
        _alertWindow?.ForceClose();
        Shutdown();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        _alertWindow?.ForceClose();
        base.OnSessionEnding(e);
    }

    private void Post(Action action) => Dispatcher.BeginInvoke(DispatcherPriority.Normal, action);

    private void OnEvent(DenialEvent entry)
    {
        _main!.Update(entry);
        _alerts!.Update(entry);
        UpdateTray();

        // Отказ без заморозки окна не открывает: хватит всплывающей подсказки.
        if (_announced.Add(entry.Id) && !entry.Frozen && entry.Time >= _startedAt && _main.TrayBalloons)
            _tray!.ShowBalloon(Loc.F("Tray_Denied", EventText.FileName(entry.Process.ImagePath)));
    }

    private void UpdateTray() => _tray!.SetState(_main!.HasPending, _main.TrayText);

    private void ShowMainWindow()
    {
        _mainWindow ??= new MainWindow(_main!);
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Show();
        // Если главное окно открывают поверх алерта, фокус всё равно просит пользователь.
        _mainWindow.Activate();
    }

    private void SyncAlertWindow()
    {
        if (!_alerts!.HasAlert)
        {
            var window = _alertWindow;
            _alertWindow = null;
            window?.Close();
        }
        else if (_alertWindow is null)
        {
            _alertWindow = new AlertWindow(_alerts, () =>
                _alerts.Current is { } e ? _main!.Text.Report(e, Environment.UserName, Environment.MachineName) : null);
            _alertWindow.Show();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _client?.Dispose();
        _instance?.Dispose();
        base.OnExit(e);
    }
}
