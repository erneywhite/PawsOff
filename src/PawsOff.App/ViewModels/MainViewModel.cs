using System.Collections.ObjectModel;
using PawsOff.App.Backend;
using PawsOff.Core;

namespace PawsOff.App.ViewModels;

public sealed record JournalRow(DenialEvent Event, string Title, string Subtitle);

public sealed record ProgramRow(string Name, string Status, string Data, string Publisher, string Problem);

public sealed record LanguageOption(string Code, string Name);

public sealed class MainViewModel : ViewModelBase
{
    private readonly Dictionary<string, ProtectedProgramState> _programs = [];
    private readonly Action<DenialEvent> _openAlert;
    private readonly Action<AppSettings> _saveSettings;
    private readonly string[] _secretNames;
    private readonly bool _demo;
    private AppSettings _settings;
    private GuardSettings? _guardSettings;
    private bool _connected;
    private JournalRow? _selected;
    private string _message = "";

    public MainViewModel(
        bool demo, AppSettings settings, Action<AppSettings> saveSettings,
        Action<DenialEvent> openAlert, params string[] secretNames)
    {
        _demo = demo;
        _settings = settings;
        _saveSettings = saveSettings;
        _openAlert = openAlert;
        _secretNames = secretNames;
        Text = new EventText(id => _programs.GetValueOrDefault(id));
        OpenAlertCommand = new Command(() =>
        {
            if (Selected is { } row)
                _openAlert(row.Event);
        });
    }

    public EventText Text { get; }

    public ObservableCollection<JournalRow> Journal { get; } = [];
    public Command OpenAlertCommand { get; }

    public IReadOnlyList<ProgramRow> Programs => _programs.Values.Select(p => new ProgramRow(
        p.Name,
        Loc.T("Protection_" + p.Status),
        Loc.F("Programs_Data", p.DataPath),
        p.ExpectedPublisher is null ? "" : Loc.F("Programs_Publisher", p.ExpectedPublisher),
        p.Problem ?? "")).ToArray();

    public bool HasNoPrograms => _programs.Count == 0;

    public string StatusText
    {
        get
        {
            if (_demo)
                return Loc.T("Status_Demo");
            if (!_connected)
                return Loc.T("Status_Disconnected");
            var active = _programs.Values.Where(p => p.Status == ProtectionStatus.Protected)
                .Select(p => p.Name).ToArray();
            return active.Length == 0
                ? Loc.T("Status_Connected_Nothing")
                : Loc.F("Status_Connected_Protected", string.Join(", ", active));
        }
    }

    public int PendingCount => Journal.Count(r => r.Event.CanDecide);

    public string PendingText => PendingCount == 0 ? Loc.T("Status_NoPending") : Loc.F("Status_Pending", PendingCount);

    public bool IsJournalEmpty => Journal.Count == 0;

    public JournalRow? Selected
    {
        get => _selected;
        set
        {
            _selected = value;
            Raise(nameof(Selected));
            Raise(nameof(SelectedFields));
            Raise(nameof(CanOpenAlert));
            Raise(nameof(HasSelection));
        }
    }

    public bool HasSelection => Selected is not null;
    public bool CanOpenAlert => Selected?.Event.CanDecide == true;

    public IReadOnlyList<Field> SelectedFields => Selected is { } row
        ? [new(Loc.T("Field_Result"), EventText.Outcome(row.Event)), .. Text.Fields(row.Event)]
        : [];

    public string? SelectedReport => Selected is { } row ? Text.Report(row.Event, _secretNames) : null;

    public string Message
    {
        get => _message;
        set => Set(ref _message, value);
    }

    public IReadOnlyList<LanguageOption> Languages { get; } =
    [
        new("auto", Loc.T("Settings_LanguageAuto")),
        new("ru", "Русский"),
        new("en", "English"),
    ];

    public string Language
    {
        get => _settings.Language;
        set => Save(_settings with { Language = value });
    }

    public bool TrayBalloons
    {
        get => _settings.TrayBalloons;
        set => Save(_settings with { TrayBalloons = value });
    }

    public string ObservationText => YesNo(_guardSettings?.ObservationMode);
    public string FreezeText => YesNo(_guardSettings?.FreezeUnsignedPrograms);

    public string SilentDenyText => _guardSettings is null
        ? Loc.T("Field_NoData") : string.Join(", ", _guardSettings.SilentDeny);

    public void SetConnected(bool connected)
    {
        _connected = connected;
        // Без связи мы не знаем состояния охраны, старое «Защищена» показывать нельзя.
        if (!connected)
        {
            _programs.Clear();
            _guardSettings = null;
        }

        Raise();
    }

    public void Reset(IReadOnlyList<ProtectedProgramState> programs, GuardSettings settings)
    {
        _programs.Clear();
        foreach (var program in programs)
            _programs[program.Id] = program;
        _guardSettings = settings;
        Journal.Clear();
        _selected = null;
        Raise();
    }

    public void UpdateProgram(ProtectedProgramState program)
    {
        _programs[program.Id] = program;
        Raise();
    }

    /// <summary>Добавить или обновить запись, новые сверху.</summary>
    public void Update(DenialEvent e)
    {
        var row = new JournalRow(
            e,
            $"{e.Time.ToLocalTime().ToString("g", Loc.Culture)}  {EventText.FileName(e.Process.ImagePath)} → {Text.Programs(e)}",
            $"{EventText.Outcome(e)}. {Loc.F("Journal_Attempts", e.Attempts)}");

        var wasSelected = Selected?.Event.Id == e.Id;
        var index = 0;
        while (index < Journal.Count && Journal[index].Event.Id != e.Id)
            index++;

        if (index < Journal.Count)
        {
            Journal[index] = row;
        }
        else
        {
            index = 0;
            while (index < Journal.Count && Journal[index].Event.Time > e.Time)
                index++;
            Journal.Insert(index, row);
        }

        if (wasSelected)
            Selected = row;
        Raise(nameof(PendingCount));
        Raise(nameof(PendingText));
        Raise(nameof(IsJournalEmpty));
    }

    private static string YesNo(bool? value) =>
        value is null ? Loc.T("Field_NoData") : Loc.T(value.Value ? "Yes" : "No");

    private void Save(AppSettings settings)
    {
        _settings = settings;
        try
        {
            _saveSettings(settings);
            Message = "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message = Loc.T("Settings_SaveFailed");
        }
    }
}
