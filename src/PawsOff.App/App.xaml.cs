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
    private PinWindow? _pinWindow;
    private ToastWindow? _toastWindow;
    private readonly ToastQueue _toasts = new(NativeWindow.IsScreenBusy);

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
            Environment.UserName, Environment.MachineName)
        {
            Catalog = new ProgramsViewModel(_client.GuardProgramAsync, AskSkip, _client.FindPrograms),
        };
        _main.ThemeChanged += UseTheme;
        _alerts = new AlertViewModel(_client.DecideAsync, _main.Text);
        _alerts.QueueChanged += SyncAlertWindow;

        void UseToastSettings() => (_toasts.TellDenied, _toasts.Muted) = (_main.TrayBalloons, _main.Muted);
        UseToastSettings();
        _main.ToastsChanged += UseToastSettings;
        _toasts.MutedChanged += muted => _main.Muted = muted;
        _toastWindow = new ToastWindow(_toasts, OnToast);
        // Значок у часов краснеет вместе с уведомлением об ошибке, а не на каждую заминку.
        _toasts.Changed += _ => UpdateTray();

        _tray = new TrayIcon(
            ShowMainWindow,
            _client is LocalGuardClient demo ? () => Task.Run(demo.Emit) : null,
            AskToQuit);

        _client.ConnectionChanged += connected => Post(() =>
        {
            _main.SetConnected(connected);
            UpdateTray();
        });
        _client.SnapshotStarted += (programs, guard) => Post(() =>
        {
            _alerts.Clear();
            _main.Reset(programs, guard);
            // От списка зависит и надпись в шапке: новую программу показываем, даже если вкладку не открывали.
            _main.Catalog.Refresh();
            _toasts.Reset(programs);
            _toastWindow.Wake();
            UpdateTray();
            foreach (var program in programs)
                NativeWindow.RefreshFolder(program.DataPath);
        });
        _client.AccessChanged += access => Post(() => _main.SetAccess(access));
        _client.ProgramChanged += program => Post(() =>
        {
            _main.UpdateProgram(program);
            _toasts.Program(program);
            _toastWindow.Wake();
            UpdateTray();
            // Лапа на папке видна, только пока охрана включена. Служба до Проводника не достаёт: она в другом сеансе.
            NativeWindow.RefreshFolder(program.DataPath);
        });
        _client.ProgramsFound += list => Post(() =>
        {
            _main.SetPrograms(list);
            _toasts.Keep([.. list.Guarded.Select(p => p.Id)]);
            UpdateTray();
            foreach (var place in list.Programs.Where(p => p.Choice != ProgramChoice.Undecided).SelectMany(p => p.Places))
                NativeWindow.RefreshFolder(place);
        });
        _client.EventChanged += entry => Post(() => OnEvent(entry));
        _client.SelfChanged += entry => Post(() => OnSelf(entry));
        _client.Start();
        // После выхода по PIN служба замечает эту копию, включает охрану и открывает своё окно, а копию
        // закрывает. Если за три секунды не закрыла, службы нет: показываем окно, чтобы это было видно.
        var waitsForService = !options.Demo && !options.FromService && options.RequireSystemServer;
        if (waitsForService)
        {
            var wait = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            wait.Tick += (_, _) =>
            {
                wait.Stop();
                ShowMainWindow();
            };
            wait.Start();
        }

        if (options.FromService)
            _openRequests = OpenRequest.Listen(ShowMainWindow);
        if (options.Open || !options.FromService && !waitsForService)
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

    private void AskPin(PinWindow.Purpose purpose) => AskPin(purpose, null);

    // Пока PIN не придуман, спрашивать нечего: сначала придумать, потом ввести.
    private void AskSkip(IReadOnlyList<SkipItem> programs)
    {
        if (_main!.HasPin)
            AskPin(PinWindow.Purpose.Skip, null, programs);
        else
            AskPin(PinWindow.Purpose.Create, () => AskPin(PinWindow.Purpose.Skip, null, programs));
    }

    private void AskPin(PinWindow.Purpose purpose, Action? then, IReadOnlyList<SkipItem>? skip = null)
    {
        if (_pinWindow is not null)
        {
            _pinWindow.Activate();
            return;
        }

        _pinWindow = new PinWindow(_client!, purpose, skip);
        _pinWindow.Closed += (_, _) =>
        {
            var done = _pinWindow.Done;
            _pinWindow = null;
            if (purpose == PinWindow.Purpose.Exit && done)
                Quit();
            else if (done)
                then?.Invoke();
        };
        _pinWindow.Show();
        _pinWindow.Activate();
    }

    // Без связи со службой выключать нечего, а окно она всё равно откроет снова, когда поднимется.
    private void AskToQuit()
    {
        if (!_main!.HasLink || (_client is LocalGuardClient && !_main.HasPin))
            Quit();
        else if (_main.HasPin)
            AskPin(PinWindow.Purpose.Exit);
        else
            AskPin(PinWindow.Purpose.Create, () => AskPin(PinWindow.Purpose.Exit));
    }

    private void Quit()
    {
        _alertWindow?.ForceClose();
        _toastWindow?.Close();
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

        // Отказ без заморозки окна не открывает: хватит уведомления.
        _toasts.Denied(entry, _main.Text.Programs(entry), entry.LastTime >= _startedAt);
        _toastWindow!.Wake();
    }

    private void OnSelf(SelfEvent entry)
    {
        _main!.UpdateSelf(entry);
        // О неверном PIN человек знает сам. Запас в минуту: после убийства службы окно открывается позже записи.
        if (_announced.Add(entry.Id) && (entry.IsAttack && entry.Kind != SelfEventKind.WrongPin || entry.Kind == SelfEventKind.Resumed)
            && entry.Time >= _startedAt.AddMinutes(-1))
        {
            _toasts.Self(entry);
            _toastWindow!.Wake();
        }
    }

    private void OnToast(ToastAction action, Toast toast)
    {
        ShowMainWindow();
        if (toast is DeniedToast denied)
            _mainWindow!.ShowEvent(denied.Items[^1].Event);
        else if (action == ToastAction.SelfJournal)
            _mainWindow!.ShowSelf();
        else if (toast is FailedToast failed)
            _mainWindow!.ShowProgram(failed.Ids[0]);
    }

    private void UpdateTray() => _tray?.SetState(_main!.HasPending, _toasts.IsDown, _main.TrayText);

    private void ShowMainWindow()
    {
        _mainWindow ??= new MainWindow(_main!, AskPin);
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
