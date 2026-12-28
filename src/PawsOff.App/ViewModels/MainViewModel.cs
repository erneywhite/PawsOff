using System.Collections.ObjectModel;
using PawsOff.App.Backend;
using PawsOff.Core;

namespace PawsOff.App.ViewModels;

/// <summary>Строка таблицы «Охрана».</summary>
public sealed record GuardRow(
    string Id, string Name, ProgramKind Kind, ProtectionStatus Status, string StatusText,
    string Folder, string FullFolder, string Allowed, string LastDenial)
{
    public bool IsClosed => Status == ProtectionStatus.Protected;

    /// <summary>Вместо значка у программ, для которых он не нарисован.</summary>
    public string Letter => Name.Length > 0 ? Name[..1].ToUpperInvariant() : "";

    public override string ToString() => $"{Name}, {StatusText}, {Allowed}";
}

public sealed record LanguageOption(string Code, string Name)
{
    // Так вариант называет программа чтения с экрана.
    public override string ToString() => Name;
}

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
    private string? _programId;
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

    /// <summary>Вкладка «Программы».</summary>
    public ProgramsViewModel Catalog { get; init; } = new();

    public SafeViewModel Safe { get; init; } = new();

    public IQuarantineClient? QuarantineClient { private get; init; }
    public QuarantineViewModel Quarantine => field ??= new(QuarantineClient, WhyQuarantined, Text);

    // Файл карантин помнит, а причину нет: она в журнале, и та запись могла уже вытесниться.
    private DenialEvent? WhyQuarantined(QuarantinedFile file) => Journal.Select(r => r.Event)
        .Where(e => e.Decision == UserDecision.Quarantine && e.Time <= file.Time && e.Process.ImagePath.Equals(file.Path, StringComparison.OrdinalIgnoreCase))
        .MaxBy(e => e.Time);

    /// <summary>Сейф появился или пропал: полоса занимает место в таблице.</summary>
    public void SafeChanged()
    {
        Raise(nameof(HasFewPrograms));
        Raise(nameof(HasManyPrograms));
        Raise(nameof(TrayText));
    }

    public ObservableCollection<JournalRow> Journal { get; } = [];
    public ObservableCollection<SelfRow> Self { get; } = [];
    public bool IsSelfEmpty => Self.Count == 0;

    public const string FilesView = "files", SelfView = "self", QuarantineView = "quarantine";
    private string _journalView = FilesView;

    public IReadOnlyList<LanguageOption> JournalViews { get; } =
    [
        new(FilesView, Loc.T("Journal_ViewFiles")),
        new(SelfView, Loc.T("Journal_ViewSelf")),
        new(QuarantineView, Loc.T("Journal_ViewQuarantine")),
    ];

    public string JournalView
    {
        get => _journalView;
        set
        {
            if (value is null || value == _journalView)
                return;
            _journalView = value;
            foreach (var name in new[] { nameof(JournalView), nameof(IsFilesView), nameof(IsSelfView), nameof(IsQuarantineView) })
                Raise(name);
        }
    }

    public bool IsFilesView => _journalView == FilesView;
    public bool IsSelfView => _journalView == SelfView;
    public bool IsQuarantineView => _journalView == QuarantineView;
    public Command OpenAlertCommand { get; }

    /// <summary>Больше стольких программ под таблицей ничего не показываем, даже если место есть.</summary>
    private const int FewPrograms = 5;
    private const double RowHeight = 40, AroundRows = 366, SafeRow = 48, LeastDetails = 100;
    private double _height = 640;

    /// <summary>Высота окна: от неё зависит, хватит ли места подробностям программы.</summary>
    public double Height
    {
        get => _height;
        set
        {
            _height = value;
            Raise(nameof(HasFewPrograms));
            Raise(nameof(HasManyPrograms));
        }
    }

    private const int RecentRows = 4;

    public IReadOnlyList<GuardRow> Programs { get; private set; } = [];
    public IReadOnlyList<JournalRow> Recent { get; private set; } = [];

    public GuardRow? SelectedProgram
    {
        get => Programs.FirstOrDefault(p => p.Id == _programId) ?? Programs.FirstOrDefault();
        set
        {
            // null приходит от списка, когда он меняет строки, выбор при этом терять нельзя.
            if (value is null || value.Id == _programId)
                return;
            _programId = value.Id;
            Raise(nameof(SelectedProgram));
            Raise(nameof(ProgramDetails));
        }
    }

    public IReadOnlyList<Field> ProgramDetails
    {
        get
        {
            if (SelectedProgram is not { } row || !_programs.TryGetValue(row.Id, out var program))
                return [];
            var week = DateTimeOffset.Now.AddDays(-7);
            var denials = Journal.Count(r => r.Event.Time > week && r.Event.ProgramIds.Contains(program.Id));
            List<Field> fields = [new(Loc.T("Detail_Risk"), Text.Risk(program.Id))];
            if (program.ExpectedPublisher is { } publisher)
                fields.Add(new(Loc.T("Detail_Publisher"), publisher));
            if (program.Status != ProtectionStatus.Off)
                fields.Add(new(Loc.T("Detail_Denials"), Loc.F("Denials_Week", denials)));
            if (program.Problem is { } problem)
                fields.Add(new(Loc.T("Detail_Problem"), ProgramsViewModel.ProblemText(problem, program.OpenAs)));
            else if (program.Stale)
                fields.Add(new(Loc.T("Detail_Problem"), ProgramsViewModel.StaleText(program)));
            else if (program.LosesLogins)
                fields.Add(new(Loc.T("Detail_Problem"), Loc.T("Problem_Loses")));
            else if (program.Loose)
                fields.Add(new(Loc.T("Detail_Loose"), Loc.T("Problem_Loose")));
            return fields;
        }
    }

    public bool HasLink => _demo || _connected;
    public bool HasFewPrograms => Programs.Count > 0 && !HasManyPrograms;
    public bool HasManyPrograms => Programs.Count > FewPrograms
        || Programs.Count > 0 && _height - AroundRows - (Safe.IsVisible ? SafeRow : 0) - Programs.Count * RowHeight < LeastDetails;

    /// <summary>Имя программы кончается на «off», поэтому рядом с ним всегда написано, работает ли охрана.</summary>
    public string State
    {
        get
        {
            if (!HasLink)
                return "NoLink";
            if (IsSetupPage)
                return "Setup";
            var closed = Programs.Any(p => p.IsClosed);
            // Ждать, пока человек выйдет из программы, не поломка, но и файлы её пока открыты.
            var waits = _programs.Values.Count(p => p is { Status: ProtectionStatus.Off, Problem: GuardProblem.Running });
            var open = Programs.Count(p => !p.IsClosed);
            return open > waits ? closed ? "Partial" : "Off"
                : open > 0 ? closed ? "Partial" : "Setup"
                : closed ? HasPending ? "Pending" : Catalog.Moved.Count > 0 ? "Moved" : Catalog.Undecided.Count > 0 ? "New" : "On"
                : Catalog.Undecided.Count > 0 ? "Setup" : "Empty";
        }
    }

    private bool _needsSetup;

    /// <summary>Мастер первого запуска ещё не прошли до конца.</summary>
    public bool NeedsSetup
    {
        get => _needsSetup;
        set
        {
            _needsSetup = value;
            Raise();
        }
    }

    /// <summary>Вместо пустой таблицы «Охраны»: настройка не закончена, под охраной ничего нет.</summary>
    public bool IsSetupPage => _needsSetup && HasLink && Programs.Count == 0;

    public string StateText => Loc.T("State_" + State);

    public string HeadTip => State == "Moved" ? Loc.F("Tip_Moved", Catalog.Moved[0].Name) : State != "New" ? Loc.T("Tip_" + State)
        : Catalog.Undecided is [var one] ? Loc.F("Tip_New", one.Name) : Loc.F("Tip_NewMany", Catalog.Undecided.Count);

    public string HeadName => $"{Loc.T("AppName")}, {StateText}. {HeadTip}";

    public string TrayText => $"{Loc.T("AppName")}: {(HasPending && State != "Pending" ? Loc.T("State_Pending") + ", " + StateText : StateText)}" + (Safe.TrayText is { Length: > 0 } safe ? ". " + safe : "");

    public string GuardTitle => !HasLink ? Loc.T("Guard_NoLink")
        : Programs.Count == 0 ? Loc.T("Guard_Empty")
        : Loc.F("Guard_Closed", Programs.Count(p => p.IsClosed), Programs.Count);

    public string GuardNote
    {
        get
        {
            if (!HasLink)
                return Loc.T("Guard_NoLinkNote");
            // При ошибке файлы закрыты от всех, а не открыты: это разные новости.
            var open = Programs.Where(p => !p.IsClosed && p.Status != ProtectionStatus.Error).Select(p => p.Name).ToArray();
            var failed = Programs.Where(p => p.Status == ProtectionStatus.Error).Select(p => p.Name).ToArray();
            return string.Join(". ", new[] { ("Guard_Open", open), ("Guard_Failed", failed) }
                .Where(n => n.Item2.Length > 0).Select(n => Loc.F(n.Item1, string.Join(", ", n.Item2))));
        }
    }

    public string ServiceText => Loc.T(_demo ? "Bar_Demo" : _connected ? "Bar_Connected" : "Guard_NoLink");

    public int PendingCount => Journal.Count(r => r.Event.CanDecide);
    public bool HasPending => PendingCount > 0;
    // Завершившийся ждёт решения, но замороженным уже не назовёшь.
    private int FrozenCount => Journal.Count(r => r.Event is { CanDecide: true, ProcessGone: false });
    public string PendingText => FrozenCount > 0 ? Loc.F("Bar_Frozen", FrozenCount) : Loc.T("Bar_NoFrozen");

    public bool IsJournalEmpty => Journal.Count == 0;

    public JournalRow? Selected
    {
        get => _selected;
        set
        {
            _selected = value;
            Message = "";
            RaiseSelected();
        }
    }

    public bool HasSelection => Selected is not null;
    public bool CanOpenAlert => Selected?.Event.CanDecide == true;
    public bool CanOpenFolder => Selected is not null && !CanOpenAlert;
    public string SelectedTitle => Selected is { } row ? Text.JournalTitle(row.Event) : "";
    public IReadOnlyList<AlertRow> SelectedRows => Selected is { } row ? Text.AlertRows(row.Event) : [];
    public IReadOnlyList<SignLine> SelectedSigns => Selected is { } row ? EventText.SignList(row.Event) : [];
    public string SelectedSignsTitle => Selected is not { } row ? "" : Loc.F("Alert_SignsNumber", TheftSignsReader.Count(row.Signs));
    public string SelectedSignWords => Selected is not { } row ? ""
        : EventText.SignWords(row.Signs) is { Length: > 0 } words ? words : Loc.T("Journal_NoSigns");
    public string SelectedOutcome => Selected is not { } row ? ""
        : row.Event is { Decision: UserDecision.None, Frozen: false } ? Loc.T("Journal_DeniedNote") : EventText.Outcome(row.Event);
    public IReadOnlyList<MomentLine> SelectedMoments => Selected is { } row ? Text.Moments(row.Event) : [];
    public string SelectedTook => Selected is { } row ? EventText.Took(row.Event) : "";

    private void RaiseSelected()
    {
        foreach (var name in SelectedProperties)
            Raise(name);
    }

    private static readonly string[] SelectedProperties =
    [
        nameof(Selected), nameof(HasSelection), nameof(CanOpenAlert), nameof(CanOpenFolder), nameof(SelectedTitle),
        nameof(SelectedRows), nameof(SelectedSigns), nameof(SelectedSignsTitle), nameof(SelectedSignWords),
        nameof(SelectedOutcome), nameof(SelectedMoments), nameof(SelectedTook),
    ];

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
        set
        {
            if (value is not null)
                Save(_settings with { Language = value });
        }
    }

    public IReadOnlyList<LanguageOption> Themes { get; } =
    [
        new("dark", Loc.T("Theme_Dark")),
        new("light", Loc.T("Theme_Light")),
        new("auto", Loc.T("Settings_LanguageAuto")),
    ];

    public string Theme
    {
        get => _settings.Theme;
        set
        {
            if (value is null)
                return;
            Save(_settings with { Theme = value });
            ThemeChanged?.Invoke(value);
        }
    }

    /// <summary>Приложение меняет цвета сразу, даже если файл настроек не записался.</summary>
    public event Action<string>? ThemeChanged;

    public bool TrayBalloons
    {
        get => _settings.TrayBalloons;
        set
        {
            Save(_settings with { TrayBalloons = value });
            ToastsChanged?.Invoke();
        }
    }

    /// <summary>О чьих отказах не сообщать.</summary>
    public void RememberPhoenix(bool changed) => Save(_settings with { PhoenixKey = changed });

    public IReadOnlyList<MutedProgram> Muted
    {
        get => _settings.Muted;
        set
        {
            Save(_settings with { Muted = value });
            Raise(nameof(HasMuted));
            Raise(nameof(MutedText));
            ToastsChanged?.Invoke();
        }
    }

    public bool SafeMoveTold
    {
        get => _settings.SafeMoveTold;
        set => Save(_settings with { SafeMoveTold = value });
    }

    public UpdateViewModel? Updates { get; init; }
    public HealthViewModel? Health { get; init; }

    public bool CheckUpdates
    {
        get => _settings.CheckUpdates;
        set
        {
            Save(_settings with { CheckUpdates = value });
            Raise(nameof(CheckUpdates));
        }
    }

    public string? UpdateTold
    {
        get => _settings.UpdateTold;
        set => Save(_settings with { UpdateTold = value });
    }

    public DateTimeOffset? SafeCheckTold
    {
        get => _settings.SafeCheckTold;
        set => Save(_settings with { SafeCheckTold = value });
    }

    public bool HasMuted => Muted.Count > 0;
    public string MutedText => string.Join(", ", Muted.Select(m => EventText.Visible(EventText.FileName(m.Path))));

    public event Action? ToastsChanged;

    private DecoyInfo _decoys = DecoyInfo.None;

    /// <summary>Просят поставить или убрать приманки. Переключатель сдвинется, когда это сделает страж.</summary>
    public event Action<bool>? DecoysAsked;

    public bool DecoysOn
    {
        get => _decoys.On;
        set
        {
            if (value != _decoys.On)
                DecoysAsked?.Invoke(value);
            Raise(nameof(DecoysOn));
        }
    }

    public string DecoysNote => Loc.T("Settings_DecoysNote") + (!_decoys.On ? "" : "\n" + (_decoys.Spots.Count == 0 ? Loc.T(_programs.Count == 0 ? "Settings_DecoysNone" : "Settings_DecoysTaken")
        : Loc.F("Settings_DecoysNow", string.Join(", ", _decoys.Spots.Select(s => $"{EventText.NameOf(s.Id)} ({EventText.ShortFolder(s.Path)})")))));

    public void SetDecoys(DecoyInfo decoys)
    {
        _decoys = decoys;
        Raise(nameof(DecoysOn));
        Raise(nameof(DecoysNote));
    }

    public string AboutNote => Loc.F("Settings_AboutNote", Views.AboutWindow.AppVersion, Views.AboutWindow.BaseDate("d"));

    public string ObservationText => YesNo(_guardSettings?.ObservationMode);
    public string FreezeText => YesNo(_guardSettings?.FreezeUnsignedPrograms);

    public string SilentDenyText => _guardSettings is null
        ? Loc.T("Field_NoData") : _guardSettings.SilentDeny.Count == 0
            ? Loc.T("SignShort_None") : string.Join(", ", _guardSettings.SilentDeny);

    private AccessState _access = new(false, false);

    /// <summary>Без связи со службой PIN не создать и не сменить.</summary>
    public bool CanSetPin => HasLink;
    public bool CanMakeKey => HasLink && _access.HasPin;
    public bool HasPin => _access.HasPin;
    public bool HasKey => _access.HasRecoveryKey;
    public string PinButton => Loc.T(_access.HasPin ? "Settings_PinChange" : "Settings_PinCreate");
    public string KeyNote => Loc.T(_access.HasRecoveryKey ? "Settings_KeyYes" : "Settings_KeyNo");
    public string KeyButton => Loc.T(_access.HasRecoveryKey ? "Settings_KeyNew" : "Settings_KeyCreate");

    private bool _helloOn, _helloReady = true;

    /// <summary>Человек щёлкнул переключатель Windows Hello.</summary>
    public event Action<bool>? HelloAsked;

    public bool HelloOn
    {
        get => _helloOn;
        set
        {
            if (value != _helloOn)
                HelloAsked?.Invoke(value);
            Raise(nameof(HelloOn));
        }
    }

    /// <summary>Hello не настроен в самой Windows, включать нечего.</summary>
    public bool HelloMissing => !_helloReady && !_helloOn;
    public bool HasHelloSwitch => !HelloMissing;
    public string HelloNote => Loc.T(HelloMissing ? "Settings_HelloMissing" : _helloOn ? "Settings_HelloOn" : "Settings_HelloOff");

    public void SetHello(bool? on = null, bool? ready = null)
    {
        (_helloOn, _helloReady) = (on ?? _helloOn, ready ?? _helloReady);
        foreach (var name in new[] { nameof(HelloOn), nameof(HelloMissing), nameof(HasHelloSwitch), nameof(HelloNote) })
            Raise(name);
    }

    public void SetAccess(AccessState access)
    {
        _access = access;
        foreach (var name in new[] { nameof(HasPin), nameof(CanSetPin), nameof(CanMakeKey), nameof(PinButton), nameof(KeyNote), nameof(KeyButton) })
            Raise(name);
    }

    public void SetConnected(bool connected)
    {
        _connected = connected;
        // Без связи мы не знаем состояния охраны, старое «Защищена» показывать нельзя.
        if (!connected)
        {
            _programs.Clear();
            _guardSettings = null;
            Catalog.Forget();
        }

        Rebuild();
        Raise();
    }

    public void Reset(IReadOnlyList<ProtectedProgramState> programs, GuardSettings settings)
    {
        _programs.Clear();
        foreach (var program in programs)
            _programs[program.Id] = program;
        _guardSettings = settings;
        Journal.Clear();
        Self.Clear();
        _selected = null;
        Rebuild();
        Raise();
    }

    public void UpdateProgram(ProtectedProgramState program)
    {
        _programs[program.Id] = program;
        Catalog.Update(_programs);
        Rebuild();
        Raise();
    }

    public void SetPrograms(ProgramList list)
    {
        // Состояния не перезаписываем: пока список шёл, отдельным сообщением могло прийти более новое.
        foreach (var gone in _programs.Keys.Except(list.Guarded.Select(p => p.Id)).ToArray())
            _programs.Remove(gone);
        foreach (var program in list.Guarded)
            _programs.TryAdd(program.Id, program);
        Catalog.Load(list, _programs);
        Rebuild();
        Raise();
    }

    public void UpdateSelf(SelfEvent e)
    {
        var row = EventText.SelfRow(e);
        var index = Self.TakeWhile(r => r.Id != e.Id).Count();
        // Повторная попытка поднимает запись наверх: время в ней последнее.
        if (index < Self.Count)
            Self.RemoveAt(index);
        Self.Insert(Self.TakeWhile(r => r.Time > row.Time).Count(), row);
        Raise(nameof(IsSelfEmpty));
    }

    /// <summary>Добавить или обновить запись, новые сверху.</summary>
    public void Update(DenialEvent e)
    {
        var row = Text.Row(e);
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
        Quarantine.JournalChanged();
        Rebuild();
        foreach (var name in new[] { nameof(State), nameof(StateText), nameof(HeadTip), nameof(HeadName), nameof(PendingCount), nameof(HasPending), nameof(PendingText), nameof(IsJournalEmpty), nameof(ProgramDetails) })
            Raise(name);
    }

    // Списки меняются, только если изменилось видимое: иначе на каждый отказ слетал бы выбор строки.
    private void Rebuild()
    {
        var now = DateTimeOffset.Now;
        var programs = _programs.Values.Select(p => new GuardRow(
            p.Id, p.Name, p.Kind, p.Status, Loc.T("Protection_" + p.Status),
            EventText.ShortFolder(p.DataPath), p.DataPath,
            p.Status switch
            {
                ProtectionStatus.Protected => p.ExpectedPublisher ?? p.Name,
                // Том не поднялся, а настоящая папка открыта только службе.
                ProtectionStatus.Error => Loc.T("Allowed_None"),
                _ => Loc.T("Allowed_Any"),
            },
            p.Status == ProtectionStatus.Off ? Loc.T("Denials_NotWatched")
                : Journal.FirstOrDefault(r => r.Event.ProgramIds.Contains(p.Id)) is { } last
                    ? EventText.Day(last.Event.Time, now) : Loc.T("Denials_None"))).ToArray();
        if (!programs.SequenceEqual(Programs))
        {
            Programs = programs;
            foreach (var name in new[] { nameof(HeadTip), nameof(HeadName), nameof(Programs), nameof(SelectedProgram), nameof(HasFewPrograms), nameof(HasManyPrograms), nameof(IsSetupPage), nameof(GuardTitle), nameof(GuardNote), nameof(State), nameof(StateText) })
                Raise(name);
        }

        var recent = Journal.Take(RecentRows).ToArray();
        if (!recent.SequenceEqual(Recent))
        {
            Recent = recent;
            Raise(nameof(Recent));
        }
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Message = Loc.T("Settings_SaveFailed");
        }
    }
}
