using System.Windows;
using PawsOff.App.Backend;
using PawsOff.Core;
using PawsOff.Ipc;
using PawsOff.Setup;

namespace PawsOff.App.Views;

/// <summary>Страницы удаления. Лапа та же, что у установки, только не наливается, а пустеет.</summary>
public partial class SetupWindow
{
    private static readonly string[] RemovalSteps = ["Step_Files", "Step_Folders", "Step_Windows", "Step_Erase"];
    private static readonly int[] RemovalRowOf = [0, 1, 2, 2, 3, 3, 4];

    private readonly IProgramRemoval? _removal;
    private RemovalInfo? _ask;
    private DriverFate? _driver;
    /// <summary>Сейф, который человек решил оставить зашифрованным.</summary>
    private string? _kept;

    public SetupWindow(IProgramRemoval removal, bool still = false)
    {
        (_removal, _still) = (removal, still || !Motion.IsOn);
        InitializeComponent();
        Title = Caption.Text = Loc.T("Remove_Title");
        Version.Text = AboutWindow.AppVersion;
        PinField.TypeOnly(Pin);
        _look.Tick += (_, _) => _ = LookToRemoveAsync();
        Closed += (_, _) => _look.Stop();
        ShowLooking();
    }

    public async Task LookToRemoveAsync()
    {
        if (_asking || _step is not (Step.Looking or Step.SafeWait or Step.Remove))
            return;
        _asking = true;
        // Соседей WinFsp ищем пару секунд, поэтому одновременно.
        var driver = _driver is null ? _removal!.DriverAsync() : null;
        var info = await _removal!.LookAsync();
        if (driver is not null)
            _driver = await driver;
        _asking = false;
        if (_step is not (Step.Looking or Step.SafeWait or Step.Remove))
            return;
        PinMarkLine.Set(_removal.Mark);
        if (info is null)
        {
            _look.Stop();
            Fill(Step.Stuck, Loc.T("Update_Stuck"), Loc.T("Remove_StuckNote"),
                [new(Loc.T("Settings_Command"), Code: EmergencyCommand.For(FreshInstall.Folder))], Loc.T("Setup_Again"), Loc.T("Window_Close"));
            return;
        }

        var same = _step == Step.Remove && _ask is { } known && known.NeedsPin == info.NeedsPin && known.SafeOpen == info.SafeOpen
            && known.Open.Select(p => p.Id).SequenceEqual(info.Open.Select(p => p.Id));
        _ask = info;
        if (info.SafePlace != _kept)
        {
            // Уже снимали охрану, и сейф с тех пор отпущен, но никуда не делся.
            if (info.SafePlace is null)
                _kept = _result is null ? null : _kept;
            else if (_step != Step.SafeWait)
            {
                ShowSafeChoice();
                return;
            }
        }

        if (_step != Step.SafeWait || info.SafePlace is null)
        {
            if (!same)
                ShowRemove();
        }

        _look.Start();
    }

    private void ShowSafeChoice()
    {
        _look.Stop();
        Fill(Step.Safe, Loc.T("Remove_SafeTitle"), "", [], Loc.T("Remove_Next"), Loc.T("Pin_Cancel"));
        KeepNote.Text = Loc.F("Remove_KeepNote", _ask!.SafePlace!);
        SafePanel.Visibility = Visibility.Visible;
        SettleSafe();
    }

    private void SettleSafe()
    {
        KeyNote.Visibility = SafeKeep.IsChecked == true ? Visibility.Visible : Visibility.Hidden;
        Ok.IsEnabled = SafeKeep.IsChecked == true || SafeBack.IsChecked == true;
    }

    private void OnSafeChoice(object sender, RoutedEventArgs e)
    {
        if (_step == Step.Safe)
            SettleSafe();
    }

    private void AfterSafeChoice()
    {
        if (SafeKeep.IsChecked == true)
        {
            _kept = _ask!.SafePlace;
            ShowRemove();
            _look.Start();
            return;
        }

        var opened = _removal!.LeaveSafe();
        Fill(Step.SafeWait, Loc.T("Remove_WaitTitle"), Loc.T(opened ? "Remove_WaitNote" : "Remove_WaitSelf"), [], Loc.T("Remove_WaitAgain"), Loc.T("SafeLeave_Return"), hint: Loc.T("Remove_Waiting"));
        _look.Start();
    }

    private bool CanReturn => _kept is not null && _ask?.SafePlace is not null;

    private void ShowRemove()
    {
        var focus = Pin.IsKeyboardFocused || _step != Step.Remove;
        var problem = _step == Step.Remove ? Problem.Text : "";
        var info = _ask!;
        var human = info.Open.Where(ProgramExit.IsLeftToHuman).ToArray();
        Fill(Step.Remove, Loc.T("Remove_Ask"), Loc.T("Remove_Note"), Running(info.Open, info.SafeOpen, MostPrograms - 1),
            Loc.T(info.Open.Count == human.Length ? "Remove_Go" : "Remove_QuitGo"), Loc.T(CanReturn ? "SafeLeave_Return" : "Pin_Cancel"),
            hint: info.SafeOpen ? Loc.T("Update_WaitingSafe") : human.Length > 0 ? Loc.F("Update_Waiting", human[0].Name) : "",
            note: _driver switch { { Goes: true } => Loc.T("Remove_Driver"), { Neighbour: { } other } => Loc.F("Remove_DriverStays", other), _ => "" });
        DataPanel.Visibility = Visibility.Visible;
        PinPanel.Visibility = info.NeedsPin ? Visibility.Visible : Visibility.Collapsed;
        Say(problem);
        Settle();
        if (focus && info.NeedsPin)
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () => Pin.Focus());
    }

    private void ShowGone(SetupResult result)
    {
        Rest(HelloPose);
        for (var i = 0; i < SetupPour.Parts; i++)
            Paw.Pour(i, 0);
        var facts = new List<Fact>();
        if (_kept is not null)
            facts.Add(new(Loc.T("Safe_Name"), Loc.T("Remove_SafeStays"), Code: _kept));
        if (_removal!.Left is { Count: > 0 } left)
            facts.Add(new(Loc.T("Remove_LeftName"), Loc.T("Remove_Left"), Code: string.Join("\n", left)));
        else if (EraseData.IsChecked != true)
            facts.Add(new(Loc.T("Remove_DataName"), Loc.T("Remove_DataStays")));
        facts.AddRange(_removal.Problems.Select(Say).Where(t => t != "").Take(2).Select(t => new Fact(Loc.T("Remove_ProblemName"), t)));
        if (result.End == SetupEnd.Reboot)
            facts.Add(new("WinFsp", Loc.T("Remove_DriverReboot")));
        else if (_driver?.Goes == true && _removal.HasDriver)
            facts.Add(new("WinFsp", Loc.T("Remove_DriverKept")));
        Fill(Step.Updated, Loc.T("Remove_Done"), Loc.T("Remove_DoneNote"), [.. facts], Loc.T("Window_Close"),
            note: _removal.Restarted is { Count: > 0 } names ? Loc.F("Update_Restarted", string.Join(", ", names)) : "");
        Topmost = true;
    }

    private void ShowRemovalFailed(SetupResult result)
    {
        var guarding = _removal!.IsGuarding;
        for (var i = 0; i < SetupPour.Parts; i++)
            Paw.Pour(i, guarding ? 1 : 0);
        Rest(FailPose);
        var stuck = _removal.Problems.Where(RemovalInstall.Stops).ToArray();
        var facts = stuck.Take(2).Select(p => new Fact(Loc.T("Remove_FolderName"), Say(p), Code: p.Subject)).ToList();
        facts.Add(new(Loc.T("Setup_NowIs"), Loc.T(guarding ? "Update_StillGuarded" : "Remove_HalfWay"), Alarm: guarding ? "" : Loc.T("Setup_NoGuard")));
        facts.Add(new(Loc.T("Setup_Log"), Code: FreshInstall.LogFile));
        Fill(Step.Failed, Loc.T("Remove_Failed"), result.Problem switch
        {
            SetupProblem.FolderKept when stuck.Length > 0 => "",
            SetupProblem.FolderKept => Loc.F("Remove_KeptElsewhere", result.Detail),
            SetupProblem.Service => Loc.T("Remove_Service"),
            _ => Reason(result),
        }, [.. facts], Loc.T("Setup_Again"), Loc.T("Window_Close"), Loc.T("Setup_ShowLog"));
    }

    private static string Say(RecoveryProblem problem) => problem.Kind switch
    {
        RecoveryTrouble.Kept => Loc.T("Remove_Kept"),
        RecoveryTrouble.OtherDisk => Loc.F("Remove_OtherDisk", problem.Place),
        RecoveryTrouble.Rights or RecoveryTrouble.SafeRights => Loc.T("Remove_Rights"),
        RecoveryTrouble.Unplaced => Loc.F("Remove_Unplaced", problem.Subject),
        RecoveryTrouble.Missing => Loc.F("Remove_Missing", problem.Subject),
        RecoveryTrouble.Frozen => Loc.F("Remove_Frozen", problem.Subject),
        RecoveryTrouble.SafeCut => Loc.F("Remove_SafeCut", problem.Subject),
        _ => "",
    };
}
