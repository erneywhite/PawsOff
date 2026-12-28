using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using PawsOff.App.Backend;
using PawsOff.Core;
using PawsOff.Setup;

namespace PawsOff.App.Views;

/// <summary>Программа уже стоит: проверить, починить или удалить. И починка по ключу, когда страж не отвечает.</summary>
public partial class SetupWindow
{
    private readonly Func<IReadOnlyList<SetupFault>>? _check;
    private readonly Func<IProgramUpdate>? _repair;
    private readonly Func<IProgramRemoval>? _remove;
    /// <summary>Файлы открыл ключ восстановления, а не PIN.</summary>
    private bool _byKey;

    /// <summary>Та же версия уже стоит.</summary>
    /// <param name="check">Работает не в потоке окна.</param>
    public SetupWindow(Func<IReadOnlyList<SetupFault>> check, Func<IProgramUpdate> repair, Func<IProgramRemoval> remove, long size, bool still = false)
    {
        (_check, _repair, _remove, _size, _still) = (check, repair, remove, size, still || !Motion.IsOn);
        InitializeComponent();
        Version.Text = AboutWindow.AppVersion;
        PinField.TypeOnly(Pin);
        _look.Tick += (_, _) => _ = _removal is null ? LookAsync() : LookToRemoveAsync();
        Closed += (_, _) => _look.Stop();
        Paw.Put(HelloPose);
        PaintFull();
        Fill(Step.Checking, Loc.T("Setup_Installed"), Loc.T("Check_Running"), [], "", Loc.T("Window_Close"));
    }

    public async Task CheckAsync()
    {
        IReadOnlyList<SetupFault> faults;
        try
        {
            faults = await Task.Run(_check!);
        }
        catch (Exception ex)
        {
            if (_step == Step.Checking)
                Fill(Step.Checked, Loc.T("Setup_Installed"), Loc.F("Check_Failed", ex.Message), [], Loc.T("Check_Reinstall"), Loc.T("Window_Close"), Loc.T("Check_Remove"));
            return;
        }

        if (_step == Step.Checking)
            ShowChecked(faults);
    }

    public void ShowChecked(IReadOnlyList<SetupFault> faults)
    {
        if (faults.Count == 0)
        {
            Fill(Step.Healthy, Loc.T("Setup_Installed"), Loc.T("Check_Fine"), [], Loc.T("Window_Close"), Loc.T("Check_Reinstall"), Loc.T("Check_Remove"));
            No.IsCancel = false;
            return;
        }

        var off = faults.All(f => f.Kind == FaultKind.ServiceOff);
        Paw.Miss(PawPart((int)SetupPart.Guard));
        Fill(Step.Checked, Loc.T(off ? "Check_Off" : "Check_Broken"), Loc.T(off ? "Check_OffNote" : "Check_BrokenNote"), off ? [] : Describe(faults), Loc.T(off ? "Check_Reinstall" : "Check_Repair"), Loc.T("Window_Close"), Loc.T("Check_Remove"));
    }

    private static Fact[] Describe(IReadOnlyList<SetupFault> faults)
    {
        const int most = 3;
        var facts = new List<Fact>();
        void Files(FaultKind kind, string name)
        {
            var list = faults.Where(f => f.Kind == kind).Select(f => f.What).ToArray();
            if (list.Length > 0)
                facts.Add(new(Loc.T(name), Code: string.Join("\n", list.Take(most)), Small: list.Length > most ? Loc.F("Update_More", list.Length - most) : ""));
        }

        Files(FaultKind.FileMissing, "Check_Missing");
        Files(FaultKind.FileChanged, "Check_Changed");
        Files(FaultKind.FileExtra, "Check_Extra");
        var services = faults.Where(f => f.Kind is FaultKind.ServiceMissing or FaultKind.ServiceStopped or FaultKind.ServiceOff).ToArray();
        if (services.Length > 0)
            facts.Add(new(Loc.T("Check_Services"), string.Join("\n", services.Select(f => Loc.F(f.Kind == FaultKind.ServiceMissing ? "Check_ServiceMissing" : "Check_ServiceStopped", f.What)))));
        if (faults.Any(f => f.Kind == FaultKind.Driver))
            facts.Add(new("WinFsp", Loc.T("Check_Driver")));
        return [.. facts];
    }

    private void Repair()
    {
        _update = _repair!();
        No.IsCancel = true;
        Title = Caption.Text = Loc.T("Check_RepairTitle");
        ShowLooking();
        _ = LookAsync();
    }

    private void Remove()
    {
        _removal = _remove!();
        No.IsCancel = true;
        Title = Caption.Text = Loc.T("Remove_Title");
        ShowLooking();
        _ = LookToRemoveAsync();
    }

    // ---- Страж не отвечает ----

    private void ShowStuck()
    {
        Fill(Step.Stuck, Loc.T("Update_Stuck"), Loc.T("Update_StuckNote"), [], Loc.T("Check_Repair"), Loc.T("Window_Close"), Loc.T("Update_AskAgain"));
        KeyPanel.Visibility = Visibility.Visible;
        SettleKey();
        if (IsLoaded)
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => KeyBox.Focus());
    }

    private void SettleKey() => Ok.IsEnabled = !_asking && RecoveryKey.IsWellFormed(KeyBox.Text);

    private void OnKey(object sender, TextChangedEventArgs e)
    {
        if (_step != Step.Stuck)
            return;
        Say(RecoveryKey.Normalize(KeyBox.Text).Length >= RecoveryKey.Length && !RecoveryKey.IsWellFormed(KeyBox.Text) ? Loc.T("Update_KeyTypo") : "");
        SettleKey();
    }

    private async Task UnlockAsync()
    {
        if (_asking || !RecoveryKey.IsWellFormed(KeyBox.Text))
            return;
        (_asking, Ok.IsEnabled, Link.IsEnabled) = (true, false, false);
        Hint.Text = Loc.T("Update_KeyChecking");
        // Верный ключ сразу снимает службы с автозапуска: закрыть окно теперь значило бы бросить починку на середине.
        (_unlocking, Cross.IsEnabled, No.IsEnabled) = (true, false, false);
        KeyOutcome outcome;
        try
        {
            outcome = await _update!.UnlockAsync(KeyBox.Text);
        }
        finally
        {
            (_unlocking, Cross.IsEnabled, No.IsEnabled) = (false, true, true);
            (_asking, Link.IsEnabled, Hint.Text) = (false, true, "");
        }

        if (!IsLoaded || _step != Step.Stuck)
            return;
        ShowUnlocked(outcome);
    }

    public void ShowUnlocked(KeyOutcome outcome)
    {
        switch (outcome)
        {
            case KeyOutcome.Ok:
                KeyBox.Clear();
                SecretClipboard.Forget();
                (_byKey, _info) = (true, new(0, false, []));
                // Сразу, без лишнего вопроса: службы уже сняты с автозапуска.
                Start();
                break;
            case KeyOutcome.Settings:
                KeyBox.Clear();
                Fill(Step.Hopeless, Loc.T("Update_BadSettings"), Loc.T("Update_BadSettingsNote"),
                    [new(Loc.T("Settings_Command"), Code: EmergencyCommand.For(FreshInstall.Folder))], "", Loc.T("Window_Close"));
                break;
            default:
                SettleKey();
                Say(Loc.T(outcome switch { KeyOutcome.Wrong => "Update_KeyWrong", KeyOutcome.NotSet => "Update_KeyNone", _ => "Update_KeySilent" }));
                KeyBox.Focus();
                break;
        }
    }
}
