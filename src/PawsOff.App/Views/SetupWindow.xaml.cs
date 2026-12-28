using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using PawsOff.App.Backend;
using PawsOff.Core;
using PawsOff.Ipc;
using PawsOff.Setup;

namespace PawsOff.App.Views;

/// <summary>Окно установщика: одна кнопка, а ход видно по лапе.</summary>
public partial class SetupWindow : Window
{
    public delegate SetupResult Work(Action<SetupPart, double> progress, CancellationToken stop);

    public sealed record Fact(string Name, string Value = "", string Small = "", string Code = "", string Alarm = "");

    public sealed record StepRow(string Name, string Note, bool IsWaiting, bool IsDone);

    private enum Step { Start, Installed, Looking, Update, Stuck, Run, Failed, Reboot, Late, Updated, Safe, SafeWait, Remove, Checking, Healthy, Checked, Hopeless }

    // Больше программ на страницу не влезет.
    private const int MostPrograms = 3;

    // Те же места, что у лапы на приветствии мастера: когда откроется его окно, она не прыгнет.
    private static readonly PawPose HelloPose = new(530, 261, 300, -10), WorkPose = new(532, 168, 300, 0), FailPose = new(540, 190, 280, 9);
    private static readonly string[] StepNames = ["Step_Files", "Step_Driver", "Step_Services", "Step_Open"];
    // Какой строке списка принадлежит шаг установки.
    private static readonly int[] RowOf = [0, 1, 1, 2, 2, 3, 4];

    private readonly Work? _work;
    private IProgramUpdate? _update;
    private readonly DispatcherTimer _look = new() { Interval = TimeSpan.FromSeconds(1) };
    private UpdateInfo? _info;
    private bool _asking, _unlocking;
    private readonly long _size;
    private readonly bool _still;
    public SetupPour Pour { get; private set; } = new();
    private CancellationTokenSource? _stop;
    private SetupResult? _result;
    private Step _step;
    private int _row = -1;
    private TimeSpan _last;

    /// <summary>Чем всё кончилось; null, если человек передумал.</summary>
    public SetupEnd? End { get; private set; }

    /// <param name="size">Сколько места займёт программа.</param>
    /// <param name="driver">Подходящий WinFsp, который уже стоит; null, если его надо поставить.</param>
    /// <param name="newer">Уже стоит версия новее нашей.</param>
    public SetupWindow(Work work, long size, Version? driver, Version? newer = null, bool still = false)
    {
        (_work, _size, _still) = (work, size, still || !Motion.IsOn);
        InitializeComponent();
        Version.Text = AboutWindow.AppVersion;
        ShowStart(driver, newer);
    }

    /// <summary>Поверх прежней версии.</summary>
    public SetupWindow(IProgramUpdate update, long size, bool still = false)
    {
        (_update, _size, _still) = (update, size, still || !Motion.IsOn);
        InitializeComponent();
        Title = Caption.Text = Loc.T("Update_Title");
        Version.Text = AboutWindow.AppVersion;
        PinField.TypeOnly(Pin);
        _look.Tick += (_, _) => _ = LookAsync();
        Closed += (_, _) => _look.Stop();
        ShowLooking();
    }

    private string Key(string install) => _removal is not null ? "Remove_" + install : _update is null ? "Setup_" + install : "Update_" + install;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        NativeWindow.RoundCorners(new WindowInteropHelper(this).Handle);
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        Activate();
        if (!_still && _step == Step.Start)
            Paw.Peek();
        if (_step == Step.Checking)
            _ = CheckAsync();
        if (_step == Step.Looking)
            _ = _removal is null ? LookAsync() : LookToRemoveAsync();
    }

    // ---- Страницы ----

    private void Fill(Step step, string heading, string big, Fact[] facts, string ok, string no = "", string link = "", string hint = "", string note = "")
    {
        static Visibility If(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
        _step = step;
        (Heading.Text, Big.Text, Facts.ItemsSource) = (heading, big, facts);
        (Ok.Content, No.Content, Link.Content, Hint.Text, Note.Text, Problem.Text) = (ok, no, link, hint, note, "");
        Note.Visibility = If(note != "");
        Problem.Visibility = PinPanel.Visibility = KeyPanel.Visibility = SafePanel.Visibility = DataPanel.Visibility = Visibility.Collapsed;
        Ok.IsEnabled = true;
        // Снимок экрана с цифрами PIN никому не нужен, а вот страницу со сбоем могут захотеть показать.
        if (_work is null && new WindowInteropHelper(this).Handle is var window && window != IntPtr.Zero)
            _ = step is Step.Update or Step.Remove or Step.Stuck ? NativeWindow.HideFromCapture(window) : NativeWindow.ShowToCapture(window);
        Big.Visibility = If(big != "");
        Facts.Visibility = FactsEnd.Visibility = If(facts.Length > 0);
        Ok.Visibility = If(ok != "");
        No.Visibility = If(no != "");
        Link.Visibility = If(link != "");
        Steps.Visibility = Remains.Visibility = If(step == Step.Run);
        Cross.IsEnabled = true;
        if (IsLoaded)
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () => (step == Step.Reboot ? No : Ok).Focus()); // случайный Enter не должен перезагрузить компьютер
    }

    private void ShowStart(Version? driver, Version? newer)
    {
        Paw.Put(HelloPose);
        Paw.Paint(0, false);
        if (newer is not null)
        {
            PaintFull();
            Fill(Step.Installed, Loc.T("Setup_Newer"), Loc.F("Setup_NewerNote", newer, UpdateInstall.Ours), [], Loc.T("Window_Close"));
            return;
        }

        Fill(Step.Start, Loc.T("Setup_Hello"), Loc.T("Setup_HelloNote"),
        [
            new(Loc.T("Setup_Services"), Loc.T("Setup_ServicesNote")),
            new("WinFsp", driver is null ? Loc.T("Setup_Driver") : Loc.F("Setup_DriverHere", driver.ToString(2))),
            new(Loc.T("Setup_Place"), Loc.F("Setup_PlaceSize", _size >> 20), Loc.T("Setup_PlaceNote"), FreshInstall.Folder),
        ], Loc.T("Setup_Go"), link: Loc.T("Setup_License"), hint: Loc.T("Setup_HowLong"));
    }

    // ---- Обновление ----

    private void ShowLooking()
    {
        Paw.Put(HelloPose);
        PaintFull();
        Fill(Step.Looking, Heading2(), Loc.T("Update_Looking"), [], "", Loc.T("Window_Close"));
    }

    private void PaintFull()
    {
        for (var i = 0; i < SetupPour.Parts; i++)
            Paw.Pour(i, 1);
    }

    private bool IsRepair => _update!.From is null || _update.From == _update.To;

    private string Heading2() => _removal is not null ? Loc.T("Remove_Ask") : IsRepair ? Loc.T("Update_Repair") : Loc.F("Update_Ask", _update!.To);

    /// <summary>Узнать у стража, что запущено, и показать. Повторяется, пока человек выходит из программ.</summary>
    public async Task LookAsync()
    {
        if (_asking || _step is not (Step.Looking or Step.Update))
            return;
        _asking = true;
        var info = await _update!.LookAsync();
        _asking = false;
        if (_step is not (Step.Looking or Step.Update))
            return;
        PinMarkLine.Set(_update.Mark);
        if (info is null)
        {
            _look.Stop();
            ShowStuck();
            return;
        }

        var same = _step == Step.Update && _info is { } known && known.NeedsPin == info.NeedsPin && known.SafeOpen == info.SafeOpen && known.Open.Select(p => p.Id).SequenceEqual(info.Open.Select(p => p.Id));
        _info = info;
        if (!same)
            ShowUpdate(info);
        _look.Start();
    }

    private void ShowUpdate(UpdateInfo info)
    {
        var focus = Pin.IsKeyboardFocused || _step == Step.Looking;
        var problem = _step == Step.Update ? Problem.Text : "";
        var human = info.Open.Where(ProgramExit.IsLeftToHuman).ToArray();
        Fill(Step.Update, Heading2(), IsRepair ? "" : Loc.F("Update_FromTo", _update!.From!, _update.To), Running(info.Open, info.SafeOpen, MostPrograms),
            Loc.T(info.Open.Count == human.Length ? IsRepair ? "Update_GoRepair" : "Update_Go" : IsRepair ? "Update_QuitGoRepair" : "Update_QuitGo"), Loc.T("Update_NotNow"),
            hint: info.SafeOpen ? Loc.T("Update_WaitingSafe") : human.Length > 0 ? Loc.F("Update_Waiting", human[0].Name) : "",
            note: Loc.T(info.Open.Count > 0 ? "Update_NoteOpen" : info.RequestId == 0 ? "Update_NoteUnknown" : "Update_NoteNone"));
        PinPanel.Visibility = info.NeedsPin ? Visibility.Visible : Visibility.Collapsed;
        Say(problem);
        Settle();
        if (focus && info.NeedsPin)
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => Pin.Focus());
    }

    private static Fact[] Running(IReadOnlyList<Core.OpenProgram> open, bool safeOpen, int most)
    {
        // Тех, кого ждём, показываем первыми: в «и ещё» их не заметят.
        var list = open.OrderBy(p => ProgramExit.IsLeftToHuman(p) ? 0 : 1).ToArray();
        if (safeOpen)
            most--;
        var shown = list.Length > most + 1 ? most : list.Length;
        var facts = list.Take(shown).Select(p => new Fact(p.Name, Loc.T(ProgramExit.IsElsewhere(p) ? "Update_Elsewhere" : ProgramExit.IsLeftToHuman(p) ? "Update_QuitObs" : "Update_Running"))).ToList();
        if (safeOpen)
            facts.Insert(0, new(Loc.T("Safe_Name"), Loc.T("Update_SafeOpen")));
        if (shown < list.Length)
            facts.Add(new(Loc.F("Update_More", list.Length - shown), string.Join(", ", list.Skip(shown).Select(p => p.Name))));
        return [.. facts];
    }

    private void Say(string problem)
    {
        Problem.Text = problem;
        Problem.Visibility = problem == "" ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Settle() => Ok.IsEnabled = (_removal is null ? _info is { } info ? (info.SafeOpen, info.Open, info.NeedsPin) : null : _ask is { } ask ? (ask.SafeOpen, ask.Open, ask.NeedsPin) : ((bool SafeOpen, IReadOnlyList<Core.OpenProgram> Open, bool NeedsPin)?)null)
        is { SafeOpen: false } now && !now.Open.Any(ProgramExit.IsLeftToHuman) && (!now.NeedsPin || Pin.Password.Length >= AccessGate.MinPin);

    private void OnPin(object sender, RoutedEventArgs e)
    {
        if (Pin.Password != "")
            Say("");
        Settle();
    }

    private void OnDigitsOnly(object sender, TextCompositionEventArgs e) => e.Handled = !e.Text.All(char.IsAsciiDigit);

    private async Task AllowAsync()
    {
        _look.Stop();
        // Как раз спрашиваем стража: раньше нажатие тут терялось.
        while (_asking)
            await Task.Delay(50);
        _look.Stop();
        Settle();
        if (_step is not (Step.Update or Step.Remove) || !Ok.IsEnabled)
        {
            if (_step is Step.Update or Step.Remove)
                _look.Start();
            return;
        }

        (_asking, Ok.IsEnabled) = (true, false);
        var result = await (_removal?.AllowAsync(Pin.Password) ?? _update!.AllowAsync(Pin.Password));
        Pin.Clear();
        _asking = false;
        if (!IsLoaded)
            return;
        if (result.Outcome == PinOutcome.Ok)
        {
            Start();
            return;
        }

        Say(PinText.Refusal(result));
        Pin.Focus();
        _look.Start();
    }

    private bool IsKnownGuarded => _byKey || _info?.NeedsPin == true;

    private void ShowUpdated()
    {
        Rest(HelloPose);
        PaintFull();
        var names = _update!.Restarted;
        Fill(Step.Updated, Loc.F(IsRepair ? "Update_Repaired" : "Update_Done", _update.To), Loc.T(IsKnownGuarded ? "Update_Guarded" : "Update_CheckGuard"), [],
            Loc.T("Window_Close"), Loc.T("Update_Open"), note: (names.Count > 0 ? Loc.F("Update_Restarted", string.Join(", ", names)) + " " : "") + (IsKnownGuarded ? Loc.T("Update_SamePin") : ""));
        No.IsCancel = false;
        // Запущенные заново программы открылись бы поверх, и «Готово» никто бы не увидел.
        Topmost = true;
    }

    /// <summary>Страница хода, ещё без самой установки.</summary>
    public void BeginRun()
    {
        (Pour, _result, _row, _last) = (new(), null, -1, default);
        Topmost = false;
        Fill(Step.Run, _removal is not null ? Loc.T("Remove_Running") : _update is null ? Loc.T("Setup_Running") : IsRepair ? Loc.T("Update_RunningRepair") : Loc.F("Update_Running2", _update.To), "", [], "", hint: "");
        ShowRow();
        for (var i = 0; i < SetupPour.Parts; i++)
            Paw.Pour(i, _removal is null ? 0 : 1);
        if (_still)
            Paw.Put(WorkPose);
        else
            Paw.FlyTo(WorkPose);
    }

    private async void Start()
    {
        using var stop = _stop = new();
        BeginRun();
        NativeWindow.BlockShutdown(new WindowInteropHelper(this).Handle, Loc.T(Key("Block")));
        CompositionTarget.Rendering += OnFrame;
        var wish = new RemovalWish(EraseData.IsChecked == true, _kept);
        try
        {
            _result = await Task.Run(() => Do(wish, (part, share) => Dispatcher.BeginInvoke(() =>
            {
                Pour.Report(part, share);
                // Дальше служб отменять нечего.
                Cross.IsEnabled = part <= (_removal is null ? StepRunner.LastCancel : SetupPart.Files) && !stop.IsCancellationRequested;
            }), stop.Token));
        }
        catch (Exception ex)
        {
            _result = new(SetupEnd.Failed, SetupPart.Files, Detail: ex.Message, Clean: false);
        }

        _stop = null;
        NativeWindow.BlockShutdown(new WindowInteropHelper(this).Handle, null);
        if (_result.End is SetupEnd.Done or SetupEnd.Reboot)
            Pour.Finish(); // лапа дольётся, и OnFrame закончит
        else
            Over(_result);
    }

    private SetupResult Do(RemovalWish wish, Action<SetupPart, double> progress, CancellationToken stop) =>
        _removal is not null ? _removal.Run(_ask!.Open, wish, progress, stop) : _update is null ? _work!(progress, stop) : _update.Run(_info!.Open, progress, stop);

    private void OnFrame(object? sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        // Окно свернули или подвисло: не прыгать через всю лапу.
        var passed = _last == default ? 0 : Math.Min(100, (now - _last).TotalMilliseconds);
        if (now == _last)
            return;
        _last = now;
        Advance(_still ? passed * 4 : passed);
        if (Pour.IsFull && _result is { } result)
            Over(result);
    }

    public void Advance(double milliseconds)
    {
        var shown = Pour.Shown;
        Pour.Tick(milliseconds);
        for (var i = 0; i < SetupPour.Parts; i++)
            Paw.Pour(PawPart(i), _removal is null ? Pour.Level((SetupPart)i) : 1 - Pour.Level((SetupPart)i));
        if (Pour.Shown != shown && !_still)
            Paw.Pop(PawPart(shown));
        if (Pour.Shown != _row)
            ShowRow();
    }

    // Ладонь нарисована последней, а наливается первой.
    private static int PawPart(int step) => step == 0 ? SetupPour.Parts - 1 : step - 1;

    private void ShowRow()
    {
        _row = Pour.Shown;
        var (names, row) = _removal is null ? (StepNames, RowOf[_row]) : (RemovalSteps, RemovalRowOf[_row]);
        Steps.ItemsSource = names.Select((name, i) => new StepRow(Loc.T(Key(name)),
            i == row ? Loc.F(Key("Now_" + (SetupPart)_row), FreshInstall.Folder) : "", i > row, i < row)).ToArray();
        Remains.Text = Loc.T(_row <= (int)(_removal is null ? SetupPart.Driver : SetupPart.Service) ? "Setup_LeftMinute" : "Setup_LeftSeconds");
        // Свернуть можно, и по кнопке на панели задач видно, сколько прошло.
        TaskbarItemInfo ??= new() { ProgressState = System.Windows.Shell.TaskbarItemProgressState.Normal };
        TaskbarItemInfo.ProgressValue = (double)_row / SetupPour.Parts;
    }

    public void Over(SetupResult result)
    {
        CompositionTarget.Rendering -= OnFrame;
        TaskbarItemInfo = null;
        End = result.End;
        switch (result.End)
        {
            case SetupEnd.Done or SetupEnd.Reboot when _removal is not null:
                ShowGone(result);
                break;
            case SetupEnd.Done when _update is not null:
                ShowUpdated();
                break;
            case SetupEnd.Done when result.WindowIsLate:
                Rest(HelloPose);
                Fill(Step.Late, Loc.T("Setup_Late"), Loc.T("Setup_LateNote"), [], Loc.T("Window_Close"));
                break;
            case SetupEnd.Done or SetupEnd.Cancelled when result.Clean:
                // Окно программы уже на экране, дальше говорит мастер.
                Close();
                break;
            case SetupEnd.Reboot:
                Rest(HelloPose);
                Fill(Step.Reboot, Loc.T("Setup_Reboot"), Loc.T(Key("RebootNote")), [new(Loc.T("Setup_NowIs"), Loc.T(Key("RebootNow")), Alarm: _update is null ? Loc.T("Setup_NoGuardYet") : "")],
                    Loc.T("Setup_RebootGo"), Loc.T("Setup_Later"));
                break;
            default:
                ShowFailed(result);
                break;
        }
    }

    private void Rest(PawPose pose)
    {
        if (_still)
            Paw.Put(pose);
        else
            Paw.FlyTo(pose);
    }

    private void ShowFailed(SetupResult result)
    {
        if (_removal is not null)
        {
            ShowRemovalFailed(result);
            return;
        }

        if (_update is not null)
        {
            ShowUpdateFailed(result);
            return;
        }

        for (var i = 0; i < SetupPour.Parts; i++)
            Paw.Pour(i, 0);
        Paw.Miss(PawPart((int)result.Part));
        Rest(FailPose);
        var heading = result.End == SetupEnd.Cancelled ? "Setup_CancelFail" : result.Part switch
        {
            SetupPart.Files => "Setup_Fail_Files",
            SetupPart.CheckDriver or SetupPart.Driver => "Setup_Fail_Driver",
            _ => "Setup_Fail_Services",
        };
        Fill(Step.Failed, Loc.T(heading), Reason(result),
        [
            new(Loc.T("Setup_Undone"), Loc.T(result.Clean ? "Setup_UndoneAll" : "Setup_UndoneSome")),
            new(Loc.T("Setup_NowIs"), result.Clean ? Loc.T("Setup_AsBefore") : "", Alarm: Loc.T("Setup_NoGuard")),
            new(Loc.T("Setup_Log"), Code: FreshInstall.LogFile),
        ], Loc.T("Setup_Again"), Loc.T("Window_Close"), Loc.T("Setup_ShowLog"));
    }

    private void ShowUpdateFailed(SetupResult result)
    {
        // Прежняя версия снова сторожит, тогда и лапа остаётся полной.
        var guarding = _update!.IsGuarding;
        if (guarding)
            PaintFull();
        else
        {
            for (var i = 0; i < SetupPour.Parts; i++)
                Paw.Pour(i, 0);
            Paw.Miss(PawPart((int)result.Part));
        }

        Rest(FailPose);
        // До служб дело доходит только на третьей части, раньше прежнюю версию не трогали.
        var undone = !result.Clean ? Loc.T("Update_UndoneSome") : result.Part < SetupPart.Driver || _update.From is null ? Loc.T("Update_UndoneEarly") : Loc.F("Update_UndoneAll", _update.From);
        Fill(Step.Failed, Loc.T(result.End == SetupEnd.Cancelled ? "Setup_CancelFail" : "Update_Failed"), Reason(result),
        [
            new(Loc.T("Setup_Undone"), undone),
            new(Loc.T("Setup_NowIs"), Loc.T(guarding ? "Update_StillGuarded" : IsKnownGuarded ? "Update_ClosedForAll" : "Update_SeeLog"), Alarm: guarding ? "" : Loc.T("Update_NoGuard")),
            new(Loc.T("Setup_Log"), Code: FreshInstall.LogFile),
        ], Loc.T("Setup_Again"), Loc.T("Window_Close"), Loc.T("Setup_ShowLog"));
    }

    private string Reason(SetupResult result) => result.Problem switch
    {
        _ when result.End == SetupEnd.Cancelled => "",
        SetupProblem.NoSpace => Loc.F("Setup_NoSpace", (_size >> 20) + 200),
        SetupProblem.Busy => Loc.F("Setup_Busy", result.Code),
        SetupProblem.Driver when result.Part == SetupPart.CheckDriver => Loc.T("Setup_Damaged"),
        SetupProblem.Driver => Loc.F("Setup_DriverCode", result.Code),
        SetupProblem.FileInUse => Loc.T("Setup_InUse"),
        SetupProblem.SafeOpen => Loc.T("Update_SafeOpenStop"),
        SetupProblem.ProgramOpen => Loc.F("Update_ProgramOpen", result.Detail),
        SetupProblem.Service when result.Code == 0 => Loc.T("Update_ServiceSilent"),
        SetupProblem.Service => Loc.F("Setup_ServiceCode", result.Code),
        _ => result.Detail,
    };

    // ---- Кнопки ----

    private void OnOk(object sender, RoutedEventArgs e)
    {
        switch (_step)
        {
            case Step.Checked:
                Repair();
                break;
            case Step.Stuck when _removal is null:
                _ = UnlockAsync();
                break;
            case Step.Failed or Step.Stuck when _work is null:
                ShowLooking();
                _ = _removal is null ? LookAsync() : LookToRemoveAsync();
                break;
            case Step.Safe or Step.SafeWait:
                AfterSafeChoice();
                break;
            case Step.Update or Step.Remove:
                _ = AllowAsync();
                break;
            case Step.Start or Step.Failed:
                Start();
                break;
            case Step.Reboot:
                using (Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"), "/r /t 0") { UseShellExecute = false, CreateNoWindow = true }))
                    Close();
                break;
            default:
                Close();
                break;
        }
    }

    private void OnLink(object sender, RoutedEventArgs e)
    {
        if (_step == Step.Failed)
            Explorer.Select(FreshInstall.LogFile);
        else if (_step is Step.Healthy or Step.Checked)
            Remove();
        else if (_step == Step.Stuck)
        {
            ShowLooking();
            _ = LookAsync();
        }
        else
            Explorer.OpenFolder("https://www.gnu.org/licenses/gpl-3.0.html"); // через Проводник, чтобы браузер не получил наши права
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnClose(object sender, RoutedEventArgs e)
    {
        if ((_step == Step.SafeWait || _step == Step.Remove && CanReturn) && !_asking && ReferenceEquals(sender, No))
        {
            _kept = null;
            ShowSafeChoice();
            return;
        }

        if (_step == Step.Healthy && ReferenceEquals(sender, No))
        {
            Repair();
            return;
        }

        // Окно уже запущено и ждёт в трее, второй запуск только покажет его.
        if (_step == Step.Updated && ReferenceEquals(sender, No))
            UserLaunch.Start(Path.Combine(FreshInstall.Folder, "PawsOff.App.exe"), "");
        Close();
    }

    /// <summary>Файлы и службы меняются прямо сейчас: выход из Windows оборвал бы это на полпути.</summary>
    public bool IsBusy => _unlocking || _step == Step.Run && _result is null;

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        // Закрыли, пока доливалась лапа: дело уже сделано.
        if (_result is { } result)
            End = result.End;
        if (!IsBusy)
            return;
        // Сначала всё отменить, потом закрыться. После запуска служб крестик выключен, а Alt+F4 просто не слушаем.
        // Проверку ключа не отменить: она недолгая, ждём её.
        e.Cancel = true;
        if (!Cross.IsEnabled)
            return;
        Cross.IsEnabled = false;
        _stop?.Cancel();
        Remains.Text = Loc.T("Setup_Cancelling");
    }
}
