using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using PawsOff.App.Backend;
using PawsOff.App.ViewModels;
using PawsOff.App.Views;
using PawsOff.Core;
using PawsOff.Core.Catalog;
using PawsOff.Setup;

namespace PawsOff.App;

public partial class App : Application
{
    private readonly DateTimeOffset _startedAt = DateTimeOffset.Now;
    private Mutex? _instance;
    private System.Windows.Interop.HwndSource? _openRequests;
    private IGuardClient? _client;
    private MainViewModel? _main;
    private AlertViewModel? _alerts;
    private MainWindow? _mainWindow;
    private AlertWindow? _alertWindow;
    private MoveViewModel? _move;
    private MoveWindow? _moveWindow;
    private TrayIcon? _tray;
    private readonly Releases _releases = new();
    private readonly WindowFailures _failures = new();
    private PinWindow? _pinWindow;
    private WizardViewModel? _wizard;
    private bool _wizardShown;
    private ToastWindow? _toastWindow;
    private PhoenixKeeper? _phoenix;
    private DiscordClient? _discord;
    private ProgramList? _found;
    private readonly ToastQueue _toasts = new(NativeWindow.IsScreenBusy, () => TimeSpan.FromMilliseconds(Environment.TickCount64));
    private SafeWindow? _safeWindow;
    private SafeMoveWindow? _safeMove;
    private SafeDamageWindow? _safeDamage;
    private SafeLeaveWindow? _safeLeave;
    private DateTimeOffset _moveAsked;
    private bool _damageAsked;
    private DateTimeOffset _safeAsked;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var options = AppOptions.Parse(e.Args);

        if (options.Setup || options.Remove)
        {
            SetUpProgram(options.Remove);
            return;
        }

        if (options.Forget)
        {
            ProfileTraces.Forget(options.ForgetAll);
            Shutdown();
            return;
        }

        if (options.Take)
        {
            Take();
            return;
        }

        // Окно от службы на мьютекс не смотрит: его имя мог занять кто угодно, и окно не открылось бы никогда.
        if (!options.FromService)
        {
            _instance = new Mutex(true, options.Demo ? @"Local\PawsOff.App.Demo" : @"Local\PawsOff.App", out var first);
            if (!first || (!options.Demo && OpenRequest.Send(options.OpenSafe, options.LeaveSafe)))
            {
                Shutdown();
                return;
            }
        }

        // Демонстрация ничего не оставляет в профиле пользователя.
        ViewModels.EventText.Home = options.Demo ? null : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var directory = options.Demo
            ? Path.Combine(Path.GetTempPath(), "PawsOff-demo")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PawsOff");
        var settingsPath = Path.Combine(directory, "app.json");
        var settings = SettingsFile.Load<AppSettings>(settingsPath, most: 1 << 20);
        Loc.Use(settings.Language);
        UseTheme(settings.Theme);

        _client = options.Demo
            ? new LocalGuardClient(directory, options.DemoInterval, empty: options.Wizard, moved: options.Moved)
            : new PipeGuardClient(options.PipeName, options.RequireSystemServer);

        var updates = new UpdateViewModel(options.Demo ? new DemoReleases() : _releases, UpdateInstall.Ours, () => _main!.CheckUpdates, () => _main!.UpdateTold, version => _main!.UpdateTold = version);
        _main = new MainViewModel(
            options.Demo,
            settings,
            s => PlainRights.Run(() => SettingsFile.Save(settingsPath, s)),
            entry => _alerts!.Reopen(entry),
            Environment.UserName, Environment.MachineName)
        {
            Catalog = new ProgramsViewModel(GuardAsync, AskSkip, _client.FindPrograms, keep: _client.KeepMoveAsync, askTrust: AskTrust,
                discord: options.Demo ? null : DiscordClient.OnThisComputer, askClear: AskClear, restart: _client as IProgramRestart ?? new ProgramRestart()),
            Safe = new SafeViewModel(_client.Safe),
            QuarantineClient = _client.Quarantine,
            Updates = updates,
            Health = new(options.Demo ? () => [] : () => SetupCheck.Run(null), updates),
        };
        _main.Updates.Appeared += version =>
        {
            _toasts.Update(version.ToString());
            _toastWindow!.Wake();
        };
        _main.Updates.PageAsked += page => Explorer.OpenFolder(page); // через Проводник, чтобы браузер не получил наши права
        // В демонстрации настоящие ярлыки и реестр не трогаем.
        if (!options.Demo)
        {
            _phoenix = new(PhoenixStart.ForThisUser(), AskPhoenix, () =>
            {
                _toasts.PlainStart(PhoenixStart.Id);
                _toastWindow!.Wake();
            }, settings.PhoenixKey, _main.RememberPhoenix);
            var check = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            check.Tick += (_, _) => _ = _phoenix.CheckAsync();
            _discord = DiscordClient.OnThisComputer();
            check.Tick += (_, _) => CheckDiscord();
            // До конца настройки не отвлекаем.
            check.Tick += (_, _) =>
            {
                if (!_main.NeedsSetup)
                    _ = _main.Updates!.TickAsync();
            };
            check.Start();
        }

        _move = new MoveViewModel(_client.KeepMoveAsync, AskSkip, _client as IProgramRestart ?? new ProgramRestart());
        _move.PropertyChanged += (_, _) => SyncMoveWindow();
        _main.ThemeChanged += UseTheme;
        _alerts = new AlertViewModel(_client.DecideAsync, _main.Text);
        _alerts.QueueChanged += SyncAlertWindow;

        void UseToastSettings() => (_toasts.TellDenied, _toasts.Muted) = (_main.TrayBalloons, _main.Muted);
        UseToastSettings();
        _main.ToastsChanged += UseToastSettings;
        _toasts.MutedChanged += muted => _main.Muted = muted;
        _toasts.CheckTold = _main.SafeCheckTold;
        _toasts.CheckTelling += at => _main.SafeCheckTold = at;
        _toastWindow = new ToastWindow(_toasts, OnToast);
        // Значок у часов краснеет вместе с уведомлением об ошибке, а не на каждую заминку.
        _toasts.Changed += _ => UpdateTray();

        // До этого места падаем как обычно: без окна и значка держаться не за что.
        DispatcherUnhandledException += (_, args) => args.Handled = _failures.Survive(args.Exception, Path.Combine(directory, "errors.log"));
        _tray = new TrayIcon(
            ShowMainWindow,
            _client is LocalGuardClient demo ? () => Task.Run(demo.Emit) : null,
            AskToQuit,
            // Пока настройка не пройдена, PIN ещё нет и открывать нечем.
            () => _main.NeedsSetup ? null : _main.Safe.MenuText,
            _main.Safe.Menu);
        FollowSafe(options.Demo);

        _client.ConnectionChanged += connected => Post(() =>
        {
            _main.SetConnected(connected);
            _wizard?.SetLink(connected);
            if (!connected)
                _move.Forget();
            UpdateTray();
        });
        _client.SnapshotStarted += (states, guard) => Post(() =>
        {
            var programs = states.Select(Named).ToArray();
            _alerts.Clear();
            _main.Reset(programs, guard);
            foreach (var program in programs)
                _wizard?.UpdateProgram(program);
            // От списка зависит и надпись в шапке: новую программу показываем, даже если вкладку не открывали.
            _main.Catalog.Refresh();
            _toasts.Reset(programs);
            foreach (var program in programs)
            {
                _toasts.Plugins(program);
                _toasts.Stale(program);
                _toasts.Loses(program);
            }

            _toastWindow.Wake();
            UpdateTray();
            foreach (var program in programs)
                NativeWindow.RefreshFolder(program.DataPath);
        });
        _client.AccessChanged += access => Post(() =>
        {
            _main.SetAccess(access);
            if (!options.Demo || options.Wizard)
                SetUp(access, show: options.Demo || options.FromService);
        });
        _client.ProgramChanged += state => Post(() =>
        {
            var program = Named(state);
            _main.UpdateProgram(program);
            _wizard?.UpdateProgram(program);
            _move.UpdateProgram(program);
            _ = _phoenix?.Update(program);
            _toasts.Program(program);
            _toasts.Plugins(program);
            _toasts.Stale(program);
            _toasts.Loses(program);
            _toastWindow.Wake();
            UpdateTray();
            // Лапа на папке видна, только пока охрана включена. Служба до Проводника не достаёт: она в другом сеансе.
            NativeWindow.RefreshFolder(program.DataPath);
        });
        _client.ProgramsFound += found => Post(() =>
        {
            _found = found;
            var list = Named(found);
            _main.SetPrograms(list);
            _wizard?.Load(list);
            _move.Load(list);
            _ = _phoenix?.Load(list);
            _toasts.Keep([.. list.Guarded.Select(p => p.Id)]);
            UpdateTray();
            foreach (var place in list.Programs.Where(p => p.Choice != ProgramChoice.Undecided).SelectMany(p => p.Places))
                NativeWindow.RefreshFolder(place);
        });
        _client.EventChanged += entry => Post(() => OnEvent(entry));
        _client.SelfChanged += entry => Post(() => OnSelf(entry));
        DateTimeOffset? lastLeft = null;
        _client.DecoysChanged += decoys => Post(() =>
        {
            _main.SetDecoys(decoys);
            // Служба присылает это и при каждом подключении: о старом не говорим.
            if (decoys.Left is not { } left || left.At == lastLeft || left.At < _startedAt)
                return;
            lastLeft = left.At;
            _toasts.DecoyLeft(EventText.NameOf(left.Id), left.By);
            _toastWindow!.Wake();
        });
        _main.DecoysAsked += on =>
        {
            if (!on)
                AskDecoys();
            else
                _ = PlaceDecoysAsync();
        };
        if (_client.Quarantine is { } quarantine)
            quarantine.QuarantineChanged += files => Post(() => _main.Quarantine.Set(files));
        _main.Quarantine.Asked += AskReturn;
        _client.Safe.HelloChanged += on => Post(() => _main.SetHello(on));
        _main.HelloAsked += on =>
        {
            if (!on)
                _ = _client.Safe.TurnHelloOffAsync();
            else if (_main.HasPin)
                AskPin(PinWindow.Purpose.Hello);
            else
                AskPin(PinWindow.Purpose.Create, () => AskPin(PinWindow.Purpose.Hello));
        };
        _client.Forged += () => Post(() =>
        {
            var now = DateTimeOffset.Now;
            _toasts.Self(new() { Id = Guid.NewGuid(), Time = now, LastTime = now, Kind = SelfEventKind.Forged }, fresh: true);
            _toastWindow!.Wake();
        });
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
            _openRequests = OpenRequest.Listen(ShowMainWindow, OpenSafeAsked, LeaveSafeAsked, files => Post(() => MoveToSafe(files)));
        if (options.Open || !options.FromService && !waitsForService)
            ShowMainWindow();

        // Ярлык нажали, пока окно службы ещё открывалось. Наше она не признает, и оно так и висело бы без связи.
        if (!options.FromService && !options.Demo)
        {
            var twin = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            twin.Tick += (_, _) =>
            {
                if (_main is { HasLink: false } && OpenRequest.Send(options.OpenSafe, options.LeaveSafe))
                    Shutdown();
            };
            twin.Start();
        }
    }

    private void SetUpProgram(bool remove)
    {
        // Только из папки, куда распаковал пускач: она под замком администратора. Из других мест ставить нечего.
        var source = AppContext.BaseDirectory.TrimEnd('\\');
        if (!Environment.IsPrivilegedProcess || !source.Equals(FreshInstall.Folder + ".Setup", StringComparison.OrdinalIgnoreCase))
        {
            Shutdown(1);
            return;
        }

        UseTheme(new AppSettings().Theme);
        if (remove)
        {
            var removal = new ProgramRemoval(source);
            var last = new SetupWindow(removal);
            last.Closed += (_, _) =>
            {
                removal.Dispose();
                Shutdown(ExitCode(last.End));
            };
            last.Show();
            return;
        }

        var size = ProgramFolder.SizeOf(source);
        SetupWindow window;
        var now = UpdateInstall.Installed();
        if (!FreshInstall.IsInstalled || now > UpdateInstall.Ours)
        {
            // Прежнюю версию поверх новой не ставим: так возвращали бы уже закрытые дыры.
            var driver = WinFspDriver.Installed();
            window = new(new FreshInstall(source).Run, size, WinFspDriver.IsEnough(driver) ? driver : null, FreshInstall.IsInstalled ? now : null);
        }
        else
        {
            T Own<T>(T work) where T : IDisposable
            {
                Exit += (_, _) => work.Dispose();
                return work;
            }

            window = now == UpdateInstall.Ours
                ? new(() => SetupCheck.Run(source), () => Own(new ProgramUpdate(source)), () => Own(new ProgramRemoval(source)), size)
                : new(Own(new ProgramUpdate(source)), size);
        }

        window.Closed += (_, _) => Shutdown(ExitCode(window.End));
        window.Show();
    }

    private static int ExitCode(SetupEnd? end) => end switch { SetupEnd.Done => 0, SetupEnd.Reboot => 3010, null or SetupEnd.Cancelled => 1602, _ => 1603 };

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

    /// <summary>Мастер нужен, пока нет ключа восстановления: до него PIN не действует и охрану может снять кто угодно.</summary>
    private void SetUp(AccessState access, bool show)
    {
        _main!.NeedsSetup = !access.HasRecoveryKey;
        if (access.HasRecoveryKey)
        {
            // Свой ключ мастер проверяет сам. Если ключ появился в настройках, мастер больше ни к чему.
            if (_wizard is { Step: not (WizardStep.Check or WizardStep.Guard) })
            {
                _wizard = null;
                _wizardShown = false;
                _mainWindow?.DropWizard();
            }

            return;
        }

        if (_wizard is not null)
            return;
        var client = _client!;
        _wizard = new(new(
            client.FindPrograms,
            client is LocalGuardClient ? LocalGuardClient.SweepAsync : DiskSweep.RunAsync,
            client.AddPlacesAsync,
            pin => client.SetPinAsync(null, pin),
            client.ConfirmRecoveryKeyAsync,
            GuardAsync,
            client.SkipProgramsAsync,
            client as IProgramRestart ?? new ProgramRestart(),
            client.Safe));
        _wizard.Closed += () =>
        {
            _wizardShown = false;
            _mainWindow?.DropWizard();
        };
        _wizard.Finished += toPrograms =>
        {
            _wizardShown = false;
            _mainWindow?.FinishWizard(toPrograms);
        };
        _wizardShown = true;
        // Копию, открытую рядом со службой, та сейчас закроет: пусть откроет окно сама.
        if (show || _mainWindow is not null)
            ShowMainWindow();
    }

    private void ResumeSetup()
    {
        if (_wizard is null)
            return;
        _wizardShown = true;
        ShowMainWindow();
    }

    // Одна дверь для вкладки и для мастера: сначала объяснить и спросить, потом менять.
    private Task<GuardActionResult> GuardAsync(string id) => _phoenix?.GuardAsync(id, _client!.GuardProgramAsync) ?? _client!.GuardProgramAsync(id);

    private bool AskPhoenix(IReadOnlyList<LaunchLine> lines) =>
        new PhoenixWindow(lines) { Owner = _mainWindow is { IsVisible: true } window ? window : null }.ShowDialog() == true;

    private void AskPin(PinWindow.Purpose purpose) => AskPin(purpose, null);

    // Пока PIN не придуман, спрашивать нечего: сначала придумать, потом ввести.
    private void AskSkip(IReadOnlyList<SkipItem> programs)
    {
        if (_main!.HasPin)
            AskPin(PinWindow.Purpose.Skip, null, programs);
        else
            AskPin(PinWindow.Purpose.Create, () => AskPin(PinWindow.Purpose.Skip, null, programs));
    }

    private void AskClear(string id)
    {
        if (_main!.HasPin)
            Ask();
        else
            AskPin(PinWindow.Purpose.Create, Ask);

        void Ask() => AskPin(PinWindow.Purpose.Clear, async () =>
        {
            if (!await DiscordClient.RemoveOldAsync())
                _main.Catalog.ClearLeftClient();
            CheckDiscord();
        }, subject: id);
    }

    private void AskReturn(ReturnRequest back)
    {
        if (_main!.HasPin)
            AskPin(PinWindow.Purpose.Return, null, back: back);
        else
            AskPin(PinWindow.Purpose.Create, () => AskPin(PinWindow.Purpose.Return, null, back: back));
    }

    private void AskDecoys()
    {
        if (_main!.HasPin)
            AskPin(PinWindow.Purpose.Decoys);
        else
            AskPin(PinWindow.Purpose.Create, () => AskPin(PinWindow.Purpose.Decoys));
    }

    private async Task PlaceDecoysAsync()
    {
        var result = await _client!.PlaceDecoysAsync();
        _main!.Message = result.Success ? "" : Loc.T("Settings_DecoysFailed");
    }

    private void AskTrust(PinRequest plugins)
    {
        if (_main!.HasPin)
            AskPin(PinWindow.Purpose.Trust, null, plugins: plugins);
        else
            AskPin(PinWindow.Purpose.Create, () => AskPin(PinWindow.Purpose.Trust, null, plugins: plugins));
    }

    private void AskPin(PinWindow.Purpose purpose, Action? then, IReadOnlyList<SkipItem>? skip = null, PinRequest? plugins = null, string subject = "", Action? needsKey = null, string? publisher = null, ReturnRequest? back = null)
    {
        // Окно «Открыть сейф» вызывает ярлыком любая программа. Человек просит о другом, и PIN должен уйти туда же.
        // И второй файл из карантина просят вернуть вместо первого: старое окно вернуло бы не тот.
        if (_pinWindow is { Asks: PinWindow.Purpose.Safe } && purpose != PinWindow.Purpose.Safe || _pinWindow is { Asks: PinWindow.Purpose.Return } && purpose == PinWindow.Purpose.Return)
            _pinWindow.Close();
        if (_pinWindow is not null)
        {
            _pinWindow.Activate();
            return;
        }

        // Алерт о переезде поверх всех окон, иначе он закрыл бы собой вопрос о PIN.
        _pinWindow = new PinWindow(_client!, purpose, skip, plugins, subject, publisher, back) { Topmost = _moveWindow is not null };
        _pinWindow.Closed += (_, _) =>
        {
            var (done, key) = (_pinWindow.Done, _pinWindow.NeedsKey);
            _pinWindow = null;
            if (purpose == PinWindow.Purpose.Exit && done)
                Quit();
            else if (done)
                then?.Invoke();
            else if (key)
                needsKey?.Invoke();
        };
        _pinWindow.Show();
        _pinWindow.Activate();
    }

    private Action _checkLink = () => { };

    private void FollowSafe(bool demo)
    {
        var safe = _main!.Safe;
        var link = demo ? null : new SidebarLink();
        var menu = demo ? null : new SafeMenu();
        if (!demo)
            MenuPackage.EnsureInBackground();
        var iconFile = Path.Combine(AppContext.BaseDirectory, "PawsOff.Safe.ico");
        var safeIcon = (File.Exists(iconFile) ? iconFile : Environment.ProcessPath) + ",0";
        void CheckLink()
        {
            // Страж не отвечает: что с сейфом, не знаем, и ссылку не трогаем.
            if (safe.Info is { } info)
            {
                link?.Sync(info.View, Loc.Shell("Safe_Folder"), safeIcon);
                menu?.Sync(info.View is null ? null : Environment.ProcessPath, Loc.Shell("SafeMove_Menu"), safeIcon);
            }
        }

        _checkLink = CheckLink;
        var visits = new SafeVisits();
        _client!.Safe.Changed += info => Post(() =>
        {
            var before = safe.Info;
            if (before?.Status == SafeStatus.Open && info?.Status != SafeStatus.Open)
                visits.Closed();
            safe.Set(info);
            _main.SafeChanged();
            _toasts.Safe(info, DateTimeOffset.Now);
            _toastWindow!.Wake();
            UpdateTray();
            CheckLink();
            if (info?.Status != SafeStatus.Open)
                _safeDamage?.Locked();
            else if (_damageAsked)
                ShowDamage();
            if ((info?.View ?? before?.View) is { } view && info is not null && info.Status != before?.Status)
            {
                NativeWindow.RefreshFolder(view);
                // И при запуске окна: прошлый раз сейф мог закрыться без нас.
                if (!demo && info.Status is not (SafeStatus.Open or SafeStatus.Closing))
                    SafeTraces.CleanInBackground(view);
            }
        });
        var looking = false;
        // Зашли в закрытый сейф: сразу спрашиваем PIN, и файлы появятся в том же окне.
        async Task VisitAsync(int tries)
        {
            if (looking || safe.Info is not { View: { } view, Status: SafeStatus.Closed or SafeStatus.Closing })
                return;
            looking = true;
            try
            {
                // Проводник читает папку чуть раньше, чем окно узнаёт о переходе.
                for (var i = 0; i < tries; i++)
                {
                    var entered = visits.Look(await Explorer.CountAsync(view));
                    if (entered && _pinWindow is null && _safeWindow is null)
                    {
                        OpenSafeAsked();
                        return;
                    }

                    if (i + 1 < tries)
                        await Task.Delay(200);
                }
            }
            finally
            {
                looking = false;
            }
        }

        _client.Safe.Knocked += knock => Post(async () =>
        {
            if (knock.Exe is null)
            {
                await VisitAsync(tries: 8);
                return;
            }

            _toasts.SafeKnocked(knock);
            _toastWindow!.Wake();
        });
        safe.Closing += _toasts.SafeClosing;
        safe.Asked += AskSafe;
        var second = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        second.Tick += async (_, _) =>
        {
            if (visits.IsWatching)
                await VisitAsync(tries: 1);
            if (safe.Info is not { Status: SafeStatus.Open or SafeStatus.Error } info)
                return;
            safe.Tick();
            _toasts.Safe(info, DateTimeOffset.Now);
            _toastWindow!.Wake();
        };
        second.Start();
        var check = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        check.Tick += (_, _) => CheckLink();
        check.Start();
    }

    private void AskSafe(SafeWish wish)
    {
        var safe = _main!.Safe;
        switch (wish)
        {
            case SafeWish.Create:
                CreateSafe(null);
                break;
            case SafeWish.Open:
                OpenSafe(() => ShowSafe(safe));
                break;
            case SafeWish.Damage:
                AskDamage();
                break;
            case SafeWish.Show:
                ShowSafe(safe);
                break;
            case SafeWish.AddProgram:
                var dialog = new OpenFileDialog
                {
                    Filter = Loc.T("Safe_ProgramFilter") + "|*.exe", AddToRecent = false,
                    InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                };
                if (dialog.ShowDialog() == true)
                    AskPin(PinWindow.Purpose.SafeProgram, null, subject: dialog.FileName);
                break;
            case SafeWish.Forget:
                LeaveSafe(safe);
                break;
        }
    }

    private void LeaveSafe(SafeViewModel safe)
    {
        void Forget() => AskPin(PinWindow.Purpose.SafeForget, null, subject: safe.Info?.Place ?? "");
        // Папка сейфа не работает: достать из неё сейчас нечего.
        if (safe.Info is not { Status: not SafeStatus.Error })
        {
            Forget();
            return;
        }

        if (_safeLeave is null)
        {
            _safeLeave = new SafeLeaveWindow(safe, _client!.Safe, SafeLeaveWindow.UsualWhere());
            _safeLeave.Keeping += Forget;
            _safeLeave.Closed += (_, _) => _safeLeave = null;
            _safeLeave.Show();
        }

        _safeLeave.Activate();
    }

    private void AskDamage()
    {
        if (_main!.Safe.IsOpen)
            ShowDamage();
        else
            OpenSafe(ShowDamage);
    }

    // После перезапуска стража имена битых файлов известны не сразу: он сперва перечитает их. Тогда окно откроется следом.
    private void ShowDamage()
    {
        if (_main!.Safe.Info is not { Status: SafeStatus.Open, View: { } view, DamagedFiles: var files, Damaged: var damaged })
        {
            _damageAsked = true;
            return;
        }

        _damageAsked = damaged > 0 && files.Count == 0;
        if (damaged == 0 || _damageAsked)
            return;
        if (_safeDamage is null)
        {
            _safeDamage = new SafeDamageWindow(view, files, damaged);
            _safeDamage.Closed += (_, _) => _safeDamage = null;
            _safeDamage.Show();
        }

        _safeDamage.Activate();
    }

    private void ShowSafe(SafeViewModel safe)
    {
        // В демонстрации такой папки нет, и Проводник открыл бы другую.
        if (_client is LocalGuardClient || safe.Info?.View is not { } view)
            return;
        // Папку назвали при создании, а Windows с тех пор могла сменить язык. Пункт в панели подписан верно, но живёт в
        // реестре пользователя, поэтому сперва сверяем, куда он ведёт.
        if (Path.GetFileName(view).StartsWith(Loc.Shell("Safe_Folder"), StringComparison.OrdinalIgnoreCase))
        {
            Explorer.OpenFolder(view);
        }
        else
        {
            _checkLink();
            Explorer.OpenSafe();
        }
    }

    private void OpenSafe(Action? then = null) =>
        AskPin(PinWindow.Purpose.Safe, then, needsKey: () => CreateSafe(_main!.Safe.Info?.Place));

    // Просьбу мог послать и вирус: чаще раза в секунду окно не открываем.
    private void OpenSafeAsked()
    {
        var now = DateTimeOffset.Now;
        var safe = _main!.Safe;
        // Дольше нельзя: человек нажал «Отмена», передумал и щёлкнул по ярлыку снова.
        if (now - _safeAsked < TimeSpan.FromSeconds(1))
            return;
        _safeAsked = now;
        if (safe.CanOpen)
            OpenSafe(ShowSafeOnce);
        else if (safe.Info?.Status == SafeStatus.Open)
            ShowSafe(safe);
    }

    // Попросить может кто угодно, но окно лишь спрашивает и без PIN ничего не сделает.
    private void LeaveSafeAsked()
    {
        if (_main!.Safe.Info is { Status: not SafeStatus.None })
            LeaveSafe(_main.Safe);
        else
            ShowMainWindow();
    }

    // Нас позвал Проводник: взять у него файлы, отдать окну службы и закрыться.
    private void Take()
    {
        var wait = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        wait.Tick += (_, _) => Shutdown();
        wait.Start();
        if (!SafeDrop.Listen(files => Post(() =>
        {
            if (!OpenRequest.Send(files))
                MessageBox.Show(Loc.T("SafeMove_NoWindow"), Loc.T("AppName"));
            Shutdown();
        })))
            Shutdown();
    }

    // Попросить мог кто угодно, поэтому без ответа человека ничего не трогаем.
    private async void MoveToSafe(IReadOnlyList<string> files)
    {
        var now = DateTimeOffset.Now;
        if (now - _moveAsked < TimeSpan.FromSeconds(1))
            return;
        _moveAsked = now;
        if (_safeMove is not null)
        {
            _safeMove.Activate();
            return;
        }

        var safe = _main!.Safe;
        if (safe.CanCreate)
        {
            CreateSafe(null);
            return;
        }

        if (safe.Info?.View is not { } view)
            return;
        // Путей могли прислать сотни тысяч: в потоке окна замерли бы и алерты.
        string?[] own = [view, safe.Info.Place];
        var (good, refused) = await Task.Run(() => SafeMover.Sort(files, own));
        if (_safeMove is not null)
            return;
        _safeMove = new SafeMoveWindow(safe, _client!.Safe, good, refused, first: !_main.SafeMoveTold);
        _safeMove.Moved += gone =>
        {
            _main.SafeMoveTold = true;
            SafeTraces.CleanInBackground(view, gone);
        };
        _safeMove.Closed += (_, _) => _safeMove = null;
        _safeMove.Show();
        _safeMove.Activate();
    }

    // Зашли через Проводник: файлы появятся в том же окне, второе ни к чему.
    private async void ShowSafeOnce()
    {
        var safe = _main!.Safe;
        if (safe.Info?.View is { } view && await Explorer.CountAsync(view) == 0)
            ShowSafe(safe);
    }

    // Ключом восстановления заворачивается сам сейф, поэтому сначала PIN и ключ, потом сейф.
    private void CreateSafe(string? known)
    {
        if (!_main!.HasPin)
            AskPin(PinWindow.Purpose.Create, Create);
        else if (!_main.HasKey)
            AskPin(PinWindow.Purpose.NewKey, Create);
        else
            Create();

        void Create()
        {
            if (_safeWindow is not null)
            {
                _safeWindow.Activate();
                return;
            }

            var demo = _client is LocalGuardClient;
            var profile = demo ? @"C:\Users\demo" : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            _safeWindow = new SafeWindow(_client!.Safe, profile, known, demo ? null : () => SafeFolders.FindOld(SafeFolders.UsualRoots(profile)));
            _safeWindow.Closed += (_, _) =>
            {
                var done = _safeWindow.Done;
                _safeWindow = null;
                if (done)
                    ShowSafe(_main!.Safe);
            };
            _safeWindow.Show();
            _safeWindow.Activate();
        }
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
        _moveWindow?.ForceClose();
        _toastWindow?.Close();
        Shutdown();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        if (Windows.OfType<SetupWindow>().Any(w => w.IsBusy))
        {
            e.Cancel = true;
            return;
        }

        _safeMove?.Halt();
        _safeLeave?.Halt();
        _alertWindow?.ForceClose();
        _moveWindow?.ForceClose();
        base.OnSessionEnding(e);
    }

    private ProtectedProgramState Named(ProtectedProgramState state) => state with { Name = DiscordClient.NameOf(state.Id, state.Name, _discord) };
    private ProgramList Named(ProgramList list) => list with { Guarded = [.. list.Guarded.Select(Named)], Programs = [.. list.Programs.Select(p => p with { Name = DiscordClient.NameOf(p.Id, p.Name, _discord) })] };

    // Discord обновили, открыли или закрыли, пока окно на экране.
    private void CheckDiscord()
    {
        var (before, now) = (_discord, DiscordClient.OnThisComputer());
        if (now == before)
            return;
        _discord = now;
        if (now?.IsPhoenix != before?.IsPhoenix && _found is { } found)
            _main!.SetPrograms(Named(found));
        else
            _main!.Catalog.Redraw();
    }

    private void Post(Action action) => Dispatcher.BeginInvoke(DispatcherPriority.Normal, action);

    private void OnEvent(DenialEvent entry)
    {
        _main!.Update(entry);
        _alerts!.Update(entry);
        UpdateTray();
        if (entry.Reason == DenialReason.WrongStart)
            _ = _phoenix?.CheckAsync();

        // Отказ без заморозки окна не открывает: хватит уведомления.
        _toasts.Denied(entry, _main.Text.Programs(entry), entry.LastTime >= _startedAt);
        _toastWindow!.Wake();
    }

    private void OnSelf(SelfEvent entry)
    {
        _main!.UpdateSelf(entry);
        // О подделке страж говорит окну сам, а это запись службы о ней же. Запас в минуту: после убийства службы окно открывается позже записи.
        _toasts.Self(entry, entry.Kind != SelfEventKind.Forged && entry.LastTime >= _startedAt.AddMinutes(-1));
        _toastWindow!.Wake();
    }

    private void OnToast(ToastAction action, Toast toast)
    {
        if (action == ToastAction.Trust && toast is PluginToast asked)
        {
            AskTrust(new(asked.Id, asked.Name, asked.Plugins));
            return;
        }

        switch (action)
        {
            case ToastAction.SafeOpen:
                OpenSafe(ShowSafeOnce);
                return;
            case ToastAction.SafeDamage:
                AskDamage();
                return;
            case ToastAction.SafeAllow when toast is SafeProgramToast wants:
                AskPin(PinWindow.Purpose.SafeProgram, null, subject: wants.Exe, publisher: wants.Publisher);
                return;
            case ToastAction.SafeMore:
                _main!.Safe.Extend();
                return;
            case ToastAction.UpdateNews:
                _main!.Updates!.OpenPage();
                return;
            case ToastAction.Update:
                ShowMainWindow();
                _mainWindow!.ShowSettings();
                _ = _main!.Updates!.InstallNowAsync();
                return;
            case ToastAction.SafeClose:
                _main!.Safe.Close();
                return;
        }

        ShowMainWindow();
        if (toast is SafeFailedToast)
            _mainWindow!.ShowGuard();
        else if (toast is DeniedToast denied)
            _mainWindow!.ShowEvent(denied.Items[^1].Event);
        else if (action == ToastAction.SelfJournal)
            _mainWindow!.ShowSelf();
        else if (toast is FailedToast failed)
            _mainWindow!.ShowProgram(failed.Ids[0]);
        else if (toast is PluginToast plugin)
            _mainWindow!.ShowProgram(plugin.Id);
        else if (toast is StaleToast stale)
            _mainWindow!.ShowProgram(stale.Ids[0]);
        else if (toast is LosesToast loses)
            _mainWindow!.ShowProgram(loses.Id);
        else if (toast is PlainStartToast plain)
            _mainWindow!.ShowProgram(plain.Id);
    }

    private void UpdateTray() => _tray?.SetState(_main!.HasPending, _toasts.IsDown, _main.TrayText);

    private void ShowMainWindow()
    {
        if (_mainWindow is null)
        {
            _mainWindow = new MainWindow(_main!, AskPin);
            // Hello могли настроить или убрать в параметрах Windows, пока окно было позади.
            _mainWindow.Activated += async (_, _) => _main!.SetHello(ready: await _client!.Safe.CanHelloAsync());
            _mainWindow.SetupRequested += ResumeSetup;
        }

        if (_wizardShown && _wizard is not null)
            _mainWindow.OpenWizard(_wizard);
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

        SyncMoveWindow();
    }

    // Замороженный процесс важнее переезда, а в мастере человек как раз выбирает, что сторожить.
    private void SyncMoveWindow()
    {
        if (!_move!.HasMove || _alerts!.HasAlert || _wizardShown)
        {
            var window = _moveWindow;
            _moveWindow = null;
            window?.ForceClose();
        }
        else if (_moveWindow is null)
        {
            _moveWindow = new MoveWindow(_move);
            _moveWindow.Show();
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
