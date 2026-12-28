using PawsOff.Setup;

namespace PawsOff.App.ViewModels;

/// <summary>
/// Строка «Проверка программы» в настройках: сверить файлы, службы и WinFsp. Сами мы свою папку менять не можем, она
/// заперта, поэтому чинит установщик той же версии, скачанный с GitHub.
/// </summary>
public sealed class HealthViewModel : ViewModelBase
{
    private enum Step { Idle, Checking, Fine, Broken, Failed }

    private readonly Func<IReadOnlyList<SetupFault>> _check;
    private readonly UpdateViewModel _updates;
    private IReadOnlyList<SetupFault> _faults = [];
    private DateTime _at;
    private Step _step;

    /// <param name="check">Работает не в потоке окна.</param>
    public HealthViewModel(Func<IReadOnlyList<SetupFault>> check, UpdateViewModel updates)
    {
        (_check, _updates) = (check, updates);
        // Пока качается установщик, вторую кнопку нажимать незачем.
        updates.PropertyChanged += (_, _) => Raise(nameof(CanPress));
    }

    public string Note => _step switch
    {
        Step.Checking => Loc.T("Health_Checking"),
        Step.Fine => Loc.F("Health_Fine", _at.ToString("t", Loc.Culture)),
        Step.Broken => Loc.F("Health_Broken", Describe(_faults)),
        Step.Failed => Loc.T("Health_Failed"),
        _ => Loc.T("Health_Idle"),
    };

    public string Button => Loc.T(_step == Step.Broken ? "Check_Repair" : "Release_Check");

    public bool CanPress => _step != Step.Checking && (_step != Step.Broken || _updates.IsFree);

    public async Task PressAsync()
    {
        if (!CanPress)
            return;
        if (_step == Step.Broken)
        {
            await _updates.RepairAsync();
            return;
        }

        Go(Step.Checking);
        try
        {
            _faults = await Task.Run(_check);
            _at = DateTime.Now;
            Go(_faults.Count == 0 ? Step.Fine : Step.Broken);
        }
        // Любая ошибка: иначе кнопка осталась бы мёртвой до перезапуска.
        catch (Exception)
        {
            Go(Step.Failed);
        }
    }

    private static string Describe(IReadOnlyList<SetupFault> faults)
    {
        IEnumerable<string> Files(FaultKind kind, string key)
        {
            var list = faults.Where(f => f.Kind == kind).ToArray();
            if (list.Length > 0)
                yield return Loc.F(key, list[0].What) + (list.Length > 1 ? " " + Loc.F("Health_More", list.Length - 1) : "");
        }

        return string.Join("; ",
        [
            .. Files(FaultKind.FileMissing, "Health_Missing"), .. Files(FaultKind.FileChanged, "Health_Changed"), .. Files(FaultKind.FileExtra, "Health_Extra"),
            .. faults.Where(f => f.Kind is FaultKind.ServiceMissing or FaultKind.ServiceStopped or FaultKind.ServiceOff).Select(f => Loc.F("Health_Service", f.What)),
            .. faults.Where(f => f.Kind == FaultKind.Driver).Select(_ => Loc.T("Health_Driver")),
        ]);
    }

    private void Go(Step step)
    {
        _step = step;
        Raise();
    }
}
