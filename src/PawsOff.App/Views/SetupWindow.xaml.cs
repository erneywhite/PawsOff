using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using PawsOff.Setup;

namespace PawsOff.App.Views;

/// <summary>Окно установщика: одна кнопка, а ход видно по лапе.</summary>
public partial class SetupWindow : Window
{
    public delegate SetupResult Work(Action<SetupPart, double> progress, CancellationToken stop);

    public sealed record Fact(string Name, string Value = "", string Small = "", string Code = "", string Alarm = "");

    public sealed record StepRow(string Name, string Note, bool IsWaiting, bool IsDone);

    private enum Step { Start, Installed, Run, Failed, Reboot, Late }

    // Те же места, что у лапы на приветствии мастера: когда откроется его окно, она не прыгнет.
    private static readonly PawPose HelloPose = new(530, 261, 300, -10), WorkPose = new(532, 168, 300, 0), FailPose = new(540, 190, 280, 9);
    private static readonly string[] StepNames = ["Setup_Step_Files", "Setup_Step_Driver", "Setup_Step_Services", "Setup_Step_Open"];
    // Какой строке списка принадлежит шаг установки.
    private static readonly int[] RowOf = [0, 1, 1, 2, 2, 3, 4];

    private readonly Work _work;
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
    public SetupWindow(Work work, long size, Version? driver, bool installed, bool still = false)
    {
        (_work, _size, _still) = (work, size, still || !Motion.IsOn);
        InitializeComponent();
        Version.Text = AboutWindow.AppVersion;
        ShowStart(driver, installed);
    }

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
    }

    // ---- Страницы ----

    private void Fill(Step step, string heading, string big, Fact[] facts, string ok, string no = "", string link = "", string hint = "")
    {
        static Visibility If(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
        _step = step;
        (Heading.Text, Big.Text, Facts.ItemsSource) = (heading, big, facts);
        (Ok.Content, No.Content, Link.Content, Hint.Text) = (ok, no, link, hint);
        Big.Visibility = If(big != "");
        Facts.Visibility = FactsEnd.Visibility = If(facts.Length > 0);
        Ok.Visibility = If(ok != "");
        No.Visibility = If(no != "");
        Link.Visibility = If(link != "");
        Steps.Visibility = Remains.Visibility = If(step == Step.Run);
        Cross.IsEnabled = true;
        if (IsLoaded)
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () => Ok.Focus());
    }

    private void ShowStart(Version? driver, bool installed)
    {
        Paw.Put(HelloPose);
        Paw.Paint(0, false);
        if (installed)
        {
            // shortcut: обновление поверх появится следующим шагом, пока только отказываемся ставить второй раз.
            Fill(Step.Installed, Loc.T("Setup_Installed"), Loc.T("Setup_InstalledNote"), [], Loc.T("Window_Close"));
            return;
        }

        Fill(Step.Start, Loc.T("Setup_Hello"), Loc.T("Setup_HelloNote"),
        [
            new(Loc.T("Setup_Services"), Loc.T("Setup_ServicesNote")),
            new("WinFsp", driver is null ? Loc.T("Setup_Driver") : Loc.F("Setup_DriverHere", driver.ToString(2))),
            new(Loc.T("Setup_Place"), Loc.F("Setup_PlaceSize", _size >> 20), Loc.T("Setup_PlaceNote"), FreshInstall.Folder),
        ], Loc.T("Setup_Go"), link: Loc.T("Setup_License"), hint: Loc.T("Setup_HowLong"));
    }

    /// <summary>Страница хода, ещё без самой установки.</summary>
    public void BeginRun()
    {
        (Pour, _result, _row, _last) = (new(), null, -1, default);
        Fill(Step.Run, Loc.T("Setup_Running"), "", [], "", hint: "");
        ShowRow();
        for (var i = 0; i < SetupPour.Parts; i++)
            Paw.Pour(i, 0);
        if (_still)
            Paw.Put(WorkPose);
        else
            Paw.FlyTo(WorkPose);
    }

    private async void Start()
    {
        using var stop = _stop = new();
        BeginRun();
        CompositionTarget.Rendering += OnFrame;
        try
        {
            _result = await Task.Run(() => _work((part, share) => Dispatcher.BeginInvoke(() =>
            {
                Pour.Report(part, share);
                // Дальше служб отменять нечего.
                Cross.IsEnabled = part <= StepRunner.LastCancel && !stop.IsCancellationRequested;
            }), stop.Token));
        }
        catch (Exception ex)
        {
            _result = new(SetupEnd.Failed, SetupPart.Files, Detail: ex.Message, Clean: false);
        }

        _stop = null;
        if (_result.End is SetupEnd.Done or SetupEnd.Reboot)
            Pour.Finish(); // лапа дольётся, и OnFrame закончит
        else
            Over(_result);
    }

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
            Paw.Pour(PawPart(i), Pour.Level((SetupPart)i));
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
        Steps.ItemsSource = StepNames.Select((name, i) => new StepRow(Loc.T(name),
            i == RowOf[_row] ? Loc.F("Setup_Now_" + (SetupPart)_row, FreshInstall.Folder) : "", i > RowOf[_row], i < RowOf[_row])).ToArray();
        Remains.Text = Loc.T(_row <= (int)SetupPart.Driver ? "Setup_LeftMinute" : "Setup_LeftSeconds");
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
                Fill(Step.Reboot, Loc.T("Setup_Reboot"), Loc.T("Setup_RebootNote"), [new(Loc.T("Setup_NowIs"), Loc.T("Setup_RebootNow"), Alarm: Loc.T("Setup_NoGuardYet"))],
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

    private string Reason(SetupResult result) => result.Problem switch
    {
        _ when result.End == SetupEnd.Cancelled => "",
        SetupProblem.NoSpace => Loc.F("Setup_NoSpace", (_size >> 20) + 200),
        SetupProblem.Busy => Loc.F("Setup_Busy", result.Code),
        SetupProblem.Driver when result.Part == SetupPart.CheckDriver => Loc.T("Setup_Damaged"),
        SetupProblem.Driver => Loc.F("Setup_DriverCode", result.Code),
        SetupProblem.FileInUse => Loc.T("Setup_InUse"),
        SetupProblem.Service => Loc.F("Setup_ServiceCode", result.Code),
        _ => result.Detail,
    };

    // ---- Кнопки ----

    private void OnOk(object sender, RoutedEventArgs e)
    {
        switch (_step)
        {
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
        else
            Explorer.OpenFolder("https://www.gnu.org/licenses/gpl-3.0.html"); // через Проводник, чтобы браузер не получил наши права
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_step != Step.Run || _result is not null)
            return;
        // Сначала всё отменить, потом закрыться. После запуска служб крестик выключен, а Alt+F4 просто не слушаем.
        e.Cancel = true;
        if (!Cross.IsEnabled)
            return;
        Cross.IsEnabled = false;
        _stop?.Cancel();
        Remains.Text = Loc.T("Setup_Cancelling");
    }
}
