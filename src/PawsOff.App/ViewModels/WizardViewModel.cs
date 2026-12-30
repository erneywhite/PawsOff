using PawsOff.App.Backend;
using PawsOff.Core;
using PawsOff.Core.Catalog;

namespace PawsOff.App.ViewModels;

public enum WizardStep { Hello, Consent, Search, Found, Choose, Copies, Pin, Key, Check, Guard }

/// <summary>Что сейчас с папкой программы на последнем шаге. Имена есть в разметке и в строках Op_*.</summary>
public enum OpState { Wait, Busy, Done, Open, Restart, Stuck, Self, Left, Fail }

public sealed record DriveRow(string Name, string State, bool IsNow)
{
    public override string ToString() => $"{Name}, {State}";
}

/// <summary>Программа, про которую надо решить, или копия её данных.</summary>
public sealed class ChoiceRow(string id, string name, ProgramIcon icon, string about, bool isCopy, bool canGuard, Action<string, string> pick) : ViewModelBase
{
    public const string Yes = "yes", No = "no";
    private string? _choice;

    public string Id => id;
    public string Name => name;
    public ProgramIcon Icon => icon;
    public string About => about;
    public bool IsCopy => isCopy;
    public bool CanGuard => canGuard;
    /// <summary>В общей таблице решённое видно по переключателю, а о нерешённом надо сказать.</summary>
    public string Mark => !canGuard ? Loc.T("Wiz_NoProgram") : Choice is null && !isCopy ? Loc.T("Programs_Undecided") : "";
    public IReadOnlyList<LanguageOption> Options { get; } = [new(Yes, Loc.T("Programs_Guard")), new(No, Loc.T("Programs_Skip"))];

    public string? Choice
    {
        get => _choice;
        set
        {
            // null присылает сам список, пока строится.
            if (value is null || value == _choice)
                return;
            _choice = value;
            pick(id, value);
            Raise(nameof(Choice));
            Raise(nameof(Mark));
        }
    }

    internal ChoiceRow With(string? choice)
    {
        _choice = choice;
        return this;
    }

    public override string ToString() => $"{name}, {about}";
}

public sealed record SoonItem(string Name, ProgramIcon Icon, string About)
{
    public override string ToString() => About.Length > 0 ? $"{Name}, {About}" : Name;
}

public sealed record SoonRow(string Title, IReadOnlyList<SoonItem> Items);

public sealed record KeyRow(string Name, string Kind, string Folder, string Password, bool IsOpen, string FullPath)
{
    public string ShowName => $"{Loc.T("Wiz_ShowInFolder")}: {Name}";
    public override string ToString() => $"{Name}, {Kind}, {Password}, {Folder}";
}

public sealed record HeadRow(string Title, string Count);

/// <summary>Строка последнего шага.</summary>
public sealed class OpRow(ProgramCard card, string name) : ViewModelBase
{
    private OpState _state;
    private string? _problem;

    public ProgramCard Card => card;
    public string Id => card.Id;
    public string Name => name;
    public ProgramIcon Icon { get; } = ProgramsViewModel.IconOf(card);
    public OpState State => _state;
    public string Text => Loc.T("Op_" + _state);
    public bool IsDone => _state == OpState.Done;
    public bool IsWorking => _state is OpState.Busy or OpState.Restart or OpState.Self;
    public bool IsCurrent => _state is OpState.Busy or OpState.Restart;
    public string Hint => _state switch
    {
        OpState.Stuck => Loc.T("Op_StuckHint"),
        OpState.Fail => _problem ?? Loc.T("Op_FailHint"),
        _ => "",
    };

    public bool HasHint => Hint.Length > 0;

    /// <summary>Мешает охране: программа запущена, и про неё ещё не решили.</summary>
    internal bool IsOpen => _state is OpState.Open or OpState.Stuck or OpState.Self;

    internal void Set(OpState state, string? problem = null)
    {
        (_state, _problem) = (state, problem);
        Raise();
    }

    public override string ToString() => $"{name}, {Text}";
}

/// <summary>То, что мастер просит у службы и у компьютера.</summary>
public sealed record WizardActions(
    Action FindPrograms,
    Func<IReadOnlyCollection<string>, IProgress<SweepState>, CancellationToken, Task<DiskFindings>> SweepAsync,
    Func<IReadOnlyList<string>, Task<GuardActionResult>> AddPlacesAsync,
    Func<string, Task<PinResult>> SetPinAsync,
    Func<string, Task<PinResult>> ConfirmKeyAsync,
    Func<string, Task<GuardActionResult>> GuardAsync,
    Func<IReadOnlyList<string>, string, Task<PinResult>> SkipAsync,
    IProgramRestart Restart,
    IHelloClient? Hello = null);

/// <summary>Мастер первого запуска: что нашёл, что выбрали, PIN, ключ и включение охраны. Про окно ничего не знает.</summary>
public sealed class WizardViewModel(WizardActions actions, TimeProvider? time = null) : ViewModelBase
{
    public const int TrailLength = 16;
    private const string Unknown = "Unknown", Harmless = "Harmless";

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<string, ProtectedProgramState> _states = [];
    private readonly Dictionary<string, string> _picks = [];
    private readonly HashSet<string> _open = [nameof(ProtectionLevel.Must), nameof(ProtectionLevel.Strong)];
    private TaskCompletionSource? _listed;
    private CancellationTokenSource? _search;
    private ProgramList? _list;
    private DiskFindings _found = new([], []);
    private SweepState? _sweep;
    private bool _linked = true;
    private bool _busy;
    private string _pin = "";
    private string _stampTime = "";
    private bool _skipFailed;

    /// <summary>Дальше главное окно; true, если охранять пока нечего и его ждут на вкладке «Программы».</summary>
    public event Action<bool>? Finished;
    /// <summary>Закрыли, не дойдя до конца.</summary>
    public event Action? Closed;
    /// <summary>Сменился шаг: true, если вперёд.</summary>
    public event Action<bool>? Moved;

    /// <summary>Пауза на строку последнего шага, чтобы отметки было видно. Весь список не дольше <see cref="LongestPace"/>.</summary>
    public TimeSpan Pace { get; set; } = TimeSpan.FromMilliseconds(120);
    public TimeSpan LongestPace { get; set; } = TimeSpan.FromSeconds(1.8);
    /// <summary>Сколько ждать, что папка закроется после выхода программы: служба проверяет раз в три секунды.</summary>
    public TimeSpan CloseTimeout { get; set; } = TimeSpan.FromSeconds(15);

    public WizardStep Step { get; private set; }
    public int Number => Step switch
    {
        WizardStep.Hello => 0,
        WizardStep.Consent => 1,
        WizardStep.Search or WizardStep.Found => 2,
        WizardStep.Choose => 3,
        WizardStep.Copies => 4,
        WizardStep.Pin => 5,
        WizardStep.Key or WizardStep.Check => 6,
        _ => 7,
    };

    public string StepText => Number == 0 ? "" : Loc.F("Wiz_Step", Number);
    public bool IsQuitting { get; private set; }

    public string Title => Step switch
    {
        WizardStep.Hello => "",
        WizardStep.Guard => GuardTitle,
        _ => Loc.T("Wiz_" + Step),
    };

    public string Note => Step switch
    {
        WizardStep.Hello or WizardStep.Search or WizardStep.Found => "",
        WizardStep.Copies when Copies.Count == 0 => "",
        WizardStep.Guard => GuardNote,
        _ => Loc.T($"Wiz_{Step}Note"),
    };

    public bool HasNote => Note.Length > 0;

    // ---- Поиск ----

    public bool IsSearching => Step == WizardStep.Search;
    public int Trail => Step == WizardStep.Found ? TrailLength
        : _sweep is { Drives.Count: > 0 } s ? (int)Math.Floor(s.Drives.Average(d => d.Part) * TrailLength) : 0;

    public string Looking => !_linked ? Loc.T("Wiz_NoLink") : _sweep is { Folder.Length: > 0 } ? Loc.T("Wiz_Looking") : Loc.T("Programs_Loading");
    public string LookingAt => _linked ? _sweep?.Folder ?? "" : "";

    public string FoundText
    {
        get
        {
            var parts = new List<string>();
            void Add(string key, int count)
            {
                if (count > 0)
                    parts.Add(Loc.N(key, count));
            }

            Add("Wiz_FoundPrograms", Cards.Count(c => !c.Copy && c.Places.Count > 0));
            Add("Wiz_FoundCopies", CopyCards.Length + SoonCopies.Length);
            Add("Wiz_FoundKeys", _found.Keys.Count);
            return parts.Count == 0 ? Loc.T("Wiz_FoundNothing")
                : Loc.F("Wiz_FoundAll", parts.Count == 1 ? parts[0] : string.Join(", ", parts[..^1]) + Loc.T("Wiz_And") + parts[^1]);
        }
    }

    public IReadOnlyList<DriveRow> Drives
    {
        get
        {
            var done = Loc.T("Wiz_Ready");
            var over = Step == WizardStep.Found;
            List<DriveRow> rows = [new(Loc.T("Wiz_Installed"), over || _sweep is not null ? done : "…", !over && _sweep is null)];
            foreach (var (name, part) in _sweep?.Drives ?? [])
                rows.Add(new(Loc.F("Wiz_Drive", name), over || part >= 1 ? done : part > 0 ? $"{(int)(part * 100)}%" : Loc.T("Wiz_NotStarted"), !over && part is > 0 and < 1));
            return rows;
        }
    }

    // ---- Выбор ----

    private IReadOnlyList<ProgramCard> Cards => _list?.Programs ?? [];
    private ProgramCard[] CopyCards => [.. Cards.Where(c => c.Copy && c.CanChoose)];
    private string[] SoonCopies => [.. _found.Copies.Where(IsSoon).Select(c => c.Path)];
    private static bool IsSoon((CatalogEntry Program, string Path) copy) => copy.Program.Support != SupportState.Ready && copy.Program.Barrier is null;
    private static bool IsNever(ProgramCard c) => c.NoSignature || c.Rivals.Count > 0 || c.Barrier is not null;
    /// <summary>Что ещё можно решить: программы, которые умею сторожить, и те копии, для которых есть сама программа.</summary>
    private IEnumerable<ProgramCard> Choices => Cards.Where(c => c.CanChoose && (c.ExePath is not null || c.Choice == ProgramChoice.Guard));

    public IReadOnlyList<object> Table { get; private set; } = [];
    public IReadOnlyList<object> Copies { get; private set; } = [];
    public bool HasNoCopies => Copies.Count == 0;

    public void Toggle(string group)
    {
        if (!_open.Remove(group))
            _open.Add(group);
        Table = [.. BuildTable()];
        Raise(nameof(Table));
    }

    private string? Pick(ProgramCard card) => _picks.GetValueOrDefault(card.Id) ?? card.Choice switch
    {
        ProgramChoice.Guard => ChoiceRow.Yes,
        ProgramChoice.Skip => ChoiceRow.No,
        // Копию человек мог забыть, а мог и хранить нарочно: за него не решаем. Незнакомого издателя пусть сначала прочтёт.
        _ => card.Copy || card.IsFork || card.Level == ProtectionLevel.Optional ? null : ChoiceRow.Yes,
    };

    private ChoiceRow Row(ProgramCard card, string name) => new ChoiceRow(card.Id, name, ProgramsViewModel.IconOf(card),
        card.Copy ? EventText.ShortFolder(card.Places[0]) : card.IsFork ? card.Publisher is { } from ? Loc.F("Wiz_ForkFrom", EventText.Visible(from)) : Loc.T("Alert_NoSignature") : Loc.T("Steal_" + card.Kind), card.Copy, Choices.Contains(card), (id, choice) => _picks[id] = choice).With(Pick(card));

    private IEnumerable<object> BuildTable()
    {
        var names = ProgramsViewModel.Names(Cards);
        foreach (var level in Enum.GetValues<ProtectionLevel>())
        {
            var all = Cards.Where(c => c.Level == level && !c.Copy).ToArray();
            if (all.Length == 0)
                continue;
            yield return new GroupRow(level.ToString(), Loc.T("Level_" + level), all.Length.ToString(Loc.Culture), _open.Contains(level.ToString()));
            if (!_open.Contains(level.ToString()))
                continue;
            foreach (var card in all.Where(c => c.CanChoose))
                yield return Row(card, names[card.Id]);
            if (all.Any(c => !c.CanChoose))
                yield return new SoonRow(Loc.T(all.Where(c => !c.CanChoose).All(IsNever) ? "Wiz_Cannot" : "Wiz_Soon"), [.. all.Where(c => !c.CanChoose).Select(c => new SoonItem(names[c.Id], ProgramsViewModel.IconOf(c), Loc.T(IsNever(c) ? ProgramsViewModel.NoteOf(c) : "Steal_" + c.Kind)))]);
        }

        foreach (var (key, known) in new[] { (Unknown, false), (Harmless, true) })
        {
            var all = (_list?.Others ?? []).Where(o => o.Known == known).ToArray();
            if (all.Length == 0)
                continue;
            yield return new GroupRow(key, Loc.T("Level_" + key), all.Length.ToString(Loc.Culture), _open.Contains(key));
            if (_open.Contains(key))
                yield return new SoonRow(Loc.T(known ? "Wiz_NothingToSteal" : "Wiz_UnknownNote"), [.. all.Select(o => new SoonItem(o.Name, new(null, false), known ? "" : o.Publisher ?? ""))]);
        }
    }

    private IEnumerable<object> BuildCopies()
    {
        var names = ProgramsViewModel.Names(Cards);
        var copies = CopyCards;
        if (copies.Length > 0)
            yield return new HeadRow(Loc.T("Wiz_OldCopies"), copies.Length.ToString(Loc.Culture));
        foreach (var card in copies)
            yield return Row(card, names[card.Id]);
        var soon = _found.Copies.Where(IsSoon).ToArray();
        if (soon.Length > 0)
            yield return new HeadRow(Loc.T("Wiz_SoonCopies"), soon.Length.ToString(Loc.Culture));
        foreach (var (program, path) in soon)
            yield return new SoonItem(program.Name, new(null, false), EventText.ShortFolder(path));
        foreach (var (password, title, mark) in new (bool?, string, string)[]
                 {
                     (false, "Wiz_KeysOpen", "Wiz_KeyOpen"), (null, "Wiz_KeysUnclear", "Wiz_KeyUnclear"), (true, "Wiz_KeysLocked", "Wiz_KeyLocked"),
                 })
        {
            var keys = _found.Keys.Where(k => k.HasPassword == password).OrderBy(k => k.Path, StringComparer.OrdinalIgnoreCase).ToArray();
            if (keys.Length > 0)
                yield return new HeadRow(Loc.T(title), keys.Length.ToString(Loc.Culture));
            foreach (var key in keys)
                yield return new KeyRow(EventText.FileName(key.Path), Loc.T("Wiz_Key" + key.Kind), EventText.ShortFolder(Path.GetDirectoryName(key.Path)!), Loc.T(mark), password == false, key.Path);
        }
    }

    // ---- PIN и ключ ----

    public string Problem { get; private set; } = "";
    /// <summary>В каком поле ошибка: 0 в первом, 1 во втором.</summary>
    public int BadField { get; private set; }
    public string Told { get; set; } = "";
    /// <summary>Ключ восстановления, пока его не проверили.</summary>
    public string? RecoveryKey { get; private set; }
    public string KeyLines => RecoveryKey?.Split('-') is { Length: 7 } groups ? string.Join(" ", groups[..4]) + "\n" + string.Join(" ", groups[4..]) : "";

    /// <summary>Hello настроен в самой Windows: есть что предложить.</summary>
    public bool CanHello { get; private set; }
    /// <summary>Выбор на шаге PIN. Включаем в самом конце: до проверки ключа PIN ещё не действует.</summary>
    public bool UseHello { get; set; }
    public string HelloText { get; private set; } = "";

    // ---- Охрана ----

    public IReadOnlyList<OpRow> Rows { get; private set; } = [];
    public string RefusedText { get; private set; } = "";
    public string UndecidedText { get; private set; } = "";
    private bool IsRestarting { get; set; }
    private OpRow[] OpenRows => [.. Rows.Where(r => r.IsOpen)];
    private bool IsRunning => Rows.Any(r => r.State is OpState.Wait or OpState.Busy);
    private bool IsEnd => Rows.Count > 0 && OpenRows.Length == 0 && !IsRunning && !IsRestarting;
    private int DoneCount => Rows.Count(r => r.IsDone);

    /// <summary>Мешают запущенные программы, и человеку надо выбрать, что с ними делать.</summary>
    public bool IsAsking => Step == WizardStep.Guard && OpenRows.Length > 0 && !IsRunning && !IsRestarting;
    public bool CanSelfClose => IsAsking && Rows.All(r => r.State != OpState.Self);
    public bool CanRestart => CanSelfClose && OpenRows.Any(r => actions.Restart.Knows(r.Card));
    public string SelfText => Loc.T(OpenRows.Length > 1 ? "Wiz_SelfMany" : "Wiz_SelfOne");
    public string RestartText => Rows.Any(r => r.State == OpState.Stuck) ? Loc.T("Wiz_Again")
        : OpenRows is [var one] ? Loc.F("Wiz_RestartOne", one.Name) : Loc.T("Wiz_RestartMany");

    /// <summary>Штамп только после последней отметки и только если хоть что-то закрыто.</summary>
    public bool HasStamp => Step == WizardStep.Guard && IsEnd && DoneCount > 0;
    public bool IsAllGuarded => HasStamp && DoneCount == Rows.Count;
    public string StampTime => _stampTime;
    public string StampWaits => Rows.Where(r => !r.IsDone).ToArray() switch
    {
        [] => "",
        [var one] => Loc.F("Wiz_StampOne", one.Name),
        var many => Loc.F("Wiz_StampMany", many.Length),
    };

    public bool HasStampWaits => HasStamp && StampWaits.Length > 0;

    private string GuardTitle
    {
        get
        {
            if (Rows.Count == 0)
                return Loc.T("Wiz_GuardNone");
            if (IsRestarting)
                return Loc.T("Wiz_GuardRestart");
            if (IsAsking)
                return OpenNames is [var one] ? Loc.F("Wiz_GuardOpenOne", one) : Loc.T("Wiz_GuardOpenMany");
            return Loc.T(!IsEnd ? "Wiz_GuardRun" : DoneCount == 0 ? "Wiz_GuardOff" : DoneCount < Rows.Count ? "Wiz_GuardPartly" : "Wiz_GuardOn");
        }
    }

    // Phoenix держит и папку старого Discord, а выйти надо один раз.
    private string[] OpenNames => [.. OpenRows.Select(r => _states.GetValueOrDefault(r.Id)?.OpenAs ?? r.Name).Distinct()];

    private string GuardNote
    {
        get
        {
            if (Rows.Count == 0)
                return Loc.T("Wiz_GuardNoneNote");
            if (!IsAsking)
                return Loc.F("Wiz_Count", DoneCount, Rows.Count) + (HasStamp ? ". " + Loc.T("Wiz_Decoys") + " " + Loc.T("Wiz_Safe") : "");
            var many = OpenNames.Length > 1 ? "Many" : "One";
            return Loc.T((Rows.Any(r => r.State == OpState.Stuck) ? "Wiz_StuckNote" : Rows.Any(r => r.State == OpState.Self) ? "Wiz_SelfNote"
                : CanRestart ? "Wiz_AskNote" : "Wiz_SelfNote") + many);
        }
    }

    // ---- Кнопки ----

    public string NextText => Loc.T(Step switch
    {
        WizardStep.Hello => "Wiz_Start",
        WizardStep.Consent => "Wiz_Yes",
        WizardStep.Key => "Key_Written",
        WizardStep.Check => "Key_Done",
        WizardStep.Guard => Rows.Count == 0 ? "Wiz_ChoosePrograms" : "Wiz_Open",
        _ => "Wiz_Next",
    });

    public bool CanNext => !_busy && !IsSearching && !IsRestarting;
    public bool CanBack => Step is not (WizardStep.Hello or WizardStep.Guard) && !IsQuitting;
    public bool HasNext => !IsAsking && !IsQuitting;
    public string FootNote => IsQuitting ? Loc.T("Wiz_QuitNote") : IsSearching ? Loc.T("Wiz_CanMinimize") : IsRestarting ? Loc.T("Wiz_RestartNote") : "";

    /// <summary>Секрет на экране: окно надо спрятать от захвата.</summary>
    public bool HasSecret => Step is WizardStep.Pin or WizardStep.Key or WizardStep.Check;

    // ---- События от службы ----

    public void SetLink(bool linked)
    {
        _linked = linked;
        Raise();
    }

    public void Load(ProgramList list)
    {
        _list = list;
        foreach (var state in list.Guarded)
            _states.TryAdd(state.Id, state);
        Table = [.. BuildTable()];
        Copies = [.. BuildCopies()];
        _listed?.TrySetResult();
        // На последнем шаге состав строк уже решён, список туда не лезет.
        Raise();
    }

    public void UpdateProgram(ProtectedProgramState state)
    {
        _states[state.Id] = state;
        if (Rows.FirstOrDefault(r => r.Id == state.Id) is not { } row || row.State is OpState.Wait or OpState.Busy or OpState.Restart)
            return;
        Settle(row);
        Stamp();
        Raise();
    }

    // ---- Ходы ----

    /// <param name="first">Первое поле шага: PIN или ключ.</param>
    /// <param name="second">PIN ещё раз.</param>
    public async Task NextAsync(string first = "", string second = "")
    {
        if (!CanNext || IsQuitting)
            return;
        switch (Step)
        {
            case WizardStep.Consent:
                await SearchAsync();
                break;
            case WizardStep.Pin:
                await SetPinAsync(first, second);
                break;
            case WizardStep.Check:
                await ConfirmAsync(first);
                break;
            case WizardStep.Guard:
                Finish();
                break;
            default:
                Go(Step + 1);
                break;
        }
    }

    public void Back()
    {
        if (!CanBack || _busy)
            return;
        _search?.Cancel();
        Go(Step switch
        {
            WizardStep.Found => WizardStep.Consent,
            _ => Step - 1,
        });
    }

    /// <summary>Крестик. На последнем шаге PIN и ключ уже действуют, спрашивать не о чем.</summary>
    public void Quit()
    {
        if (Step == WizardStep.Guard)
        {
            Finish();
            return;
        }

        IsQuitting = true;
        Raise();
    }

    public void Stay()
    {
        IsQuitting = false;
        Raise();
    }

    public void Leave()
    {
        IsQuitting = false;
        Raise();
        Closed?.Invoke();
    }

    private void Finish()
    {
        foreach (var row in Rows.Where(r => r.IsOpen))
            row.Set(OpState.Left);
        _pin = "";
        Finished?.Invoke(Rows.Count == 0);
    }

    private void Go(WizardStep step)
    {
        var forward = step > Step;
        Step = step;
        (Problem, Told) = ("", "");
        Raise();
        Moved?.Invoke(forward);
        if (step == WizardStep.Pin)
            _ = LookHelloAsync();
    }

    /// <summary>Не появился ли Hello в параметрах Windows.</summary>
    public async Task LookHelloAsync()
    {
        if (Step != WizardStep.Pin || actions.Hello is not { } hello)
            return;
        CanHello = await hello.CanHelloAsync();
        Raise();
    }

    private async Task TurnHelloOnAsync(string pin)
    {
        if (!CanHello || !UseHello || actions.Hello is not { } hello)
            return;
        void Tell(string key)
        {
            HelloText = Loc.T(key);
            Raise();
        }

        Tell("Wiz_HelloAsk");
        Tell((await hello.TurnHelloOnAsync(pin)).Outcome == PinOutcome.Ok ? "Wiz_HelloOn" : "Wiz_HelloFailed");
    }

    private async Task SearchAsync()
    {
        var search = _search = new CancellationTokenSource();
        (_sweep, _found) = (null, new([], []));
        Go(WizardStep.Search);
        _listed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        actions.FindPrograms();
        try
        {
            // Служба может перезапускаться: список придёт, когда она вернётся.
            await _listed.Task.WaitAsync(search.Token);
            // Ключи ищем и в самой .ssh, поэтому её обходим.
            var known = Cards.Where(c => c.Kind != ProgramKind.Ssh).SelectMany(c => c.Places).ToArray();
            var found = await actions.SweepAsync(known, new Progress<SweepState>(s =>
            {
                if (search != _search || Step != WizardStep.Search)
                    return;
                _sweep = s;
                foreach (var name in new[] { nameof(Trail), nameof(Looking), nameof(LookingAt), nameof(Drives) })
                    Raise(name);
            }), search.Token);
            _found = found;
            // Не вышло рассказать службе, значит, решать по копиям пока нечего, а сам список мы покажем.
            if (found.Copies.Count > 0)
                await actions.AddPlacesAsync([.. found.Copies.Select(c => c.Path)]);
            Copies = [.. BuildCopies()];
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (search == _search && Step == WizardStep.Search && !search.IsCancellationRequested)
            Go(WizardStep.Found);
    }

    private async Task SetPinAsync(string pin, string again)
    {
        if (!AccessGate.IsValidPin(pin))
            Fail("Pin_BadFormat", 0);
        else if (AccessGate.IsWeakPin(pin))
            Fail("Pin_Weak", 0);
        else if (pin != again)
            Fail("Pin_Different", 1);
        else
        {
            var result = await AskAsync(() => actions.SetPinAsync(pin));
            if (result is { Outcome: PinOutcome.Ok, RecoveryKey: { } key })
            {
                (_pin, RecoveryKey) = (pin, key);
                Go(WizardStep.Key);
            }
            else
            {
                Fail("Pin_Unavailable", 0);
            }
        }
    }

    private async Task ConfirmAsync(string key)
    {
        switch ((await AskAsync(() => actions.ConfirmKeyAsync(key))).Outcome)
        {
            case PinOutcome.Ok:
                RecoveryKey = null;
                SecretClipboard.Forget();
                await GuardAsync();
                break;
            case PinOutcome.Wrong:
                Fail("Key_Wrong", 0);
                break;
            case PinOutcome.NotSet:
                Fail("Wiz_KeyLost", 0);
                break;
            default:
                Fail("Pin_Unavailable", 0);
                break;
        }
    }

    private async Task<PinResult> AskAsync(Func<Task<PinResult>> ask)
    {
        _busy = true;
        Raise(nameof(CanNext));
        try
        {
            return await ask();
        }
        finally
        {
            _busy = false;
            Raise(nameof(CanNext));
        }
    }

    private void Fail(string key, int field)
    {
        (Problem, BadField) = (Loc.T(key), field);
        Raise();
    }

    private async Task GuardAsync()
    {
        var names = ProgramsViewModel.Names(Cards);
        var choices = Choices.ToArray();
        Rows = [.. choices.Where(c => Pick(c) == ChoiceRow.Yes).Select(c => new OpRow(c, names[c.Id]))];
        var skip = choices.Where(c => Pick(c) == ChoiceRow.No).ToArray();
        string Names(string key, IEnumerable<ProgramCard> cards) => cards.ToArray() is { Length: > 0 } some ? Loc.F(key, string.Join(", ", some.Select(c => names[c.Id]))) : "";
        RefusedText = Names("Wiz_Refused", skip);
        UndecidedText = Names("Wiz_Undecided", choices.Where(c => Pick(c) is null));
        Go(WizardStep.Guard);

        var fresh = skip.Where(c => c.Choice != ProgramChoice.Skip).Select(c => c.Id).ToArray();
        if (fresh.Length > 0)
            _skipFailed = (await actions.SkipAsync(fresh, _pin)).Outcome != PinOutcome.Ok;
        var pin = _pin;
        _pin = "";
        if (_skipFailed)
        {
            // Отказ не записался, значит, для службы это по-прежнему не решено.
            (RefusedText, UndecidedText) = ("", Names("Wiz_Undecided", choices.Where(c => Pick(c) != ChoiceRow.Yes)));
            Raise();
        }

        var pace = Rows.Count == 0 ? TimeSpan.Zero : TimeSpan.FromTicks(Math.Min(Pace.Ticks, LongestPace.Ticks / Rows.Count));
        foreach (var row in Rows)
        {
            row.Set(OpState.Busy);
            var shown = Pause(pace);
            var result = await actions.GuardAsync(row.Id);
            await shown;
            if (result.Success)
                await SettleAsync(row);
            else
                row.Set(OpState.Fail, ProgramsViewModel.ProblemText(result.Error));
            Stamp();
            Raise();
        }

        // Сначала охрана: окно Windows может ждать человека долго.
        await TurnHelloOnAsync(pin);
    }

    private static Task Pause(TimeSpan time) => time > TimeSpan.Zero ? Task.Delay(time) : Task.CompletedTask;

    /// <summary>Просим все мешающие программы выйти, по одной, закрываем папку и запускаем снова.</summary>
    public async Task RestartAsync()
    {
        if (!CanRestart)
            return;
        IsRestarting = true;
        var rows = OpenRows;
        foreach (var row in rows)
            row.Set(OpState.Open);
        Raise();
        foreach (var row in rows)
        {
            row.Set(OpState.Restart);
            Raise();
            var again = actions.Restart.Knows(row.Card) ? await actions.Restart.QuitAsync(row.Card) : null;
            if (again is null)
            {
                // Могла выйти в последний миг: тогда служба уже всё закрыла.
                if (!TrySettle(row) || row.State == OpState.Open)
                    row.Set(OpState.Stuck);
                continue;
            }

            for (var left = CloseTimeout; left > TimeSpan.Zero && IsWaiting(row.Id); left -= TimeSpan.FromMilliseconds(100))
                await Task.Delay(100);
            // Мы её выключили, нам и включать, даже если папка не закрылась.
            again();
            if (!TrySettle(row) || row.State == OpState.Open)
                row.Set(OpState.Stuck);
        }

        IsRestarting = false;
        Stamp();
        Raise();
    }

    public void SelfClose()
    {
        foreach (var row in OpenRows)
        {
            row.Set(OpState.Self);
            // Пока выбирали, из программы могли уже выйти.
            Settle(row);
        }

        Stamp();
        Raise();
    }

    public void Later()
    {
        foreach (var row in OpenRows)
            row.Set(OpState.Left);
        Stamp();
        Raise();
    }

    private bool IsWaiting(string id) => _states.GetValueOrDefault(id) is null or { Status: ProtectionStatus.Off };

    // Ответ «принял» приходит вместе с состоянием, но при перезапуске службы состояние может задержаться.
    private async Task SettleAsync(OpRow row)
    {
        for (var left = CloseTimeout; left > TimeSpan.Zero && !TrySettle(row); left -= TimeSpan.FromMilliseconds(100))
            await Task.Delay(100);
        if (row.State == OpState.Busy)
            row.Set(OpState.Fail, ProgramsViewModel.ProblemText(GuardProblem.Busy));
    }

    private bool TrySettle(OpRow row)
    {
        if (_states.GetValueOrDefault(row.Id) is not { } state || state is { Status: ProtectionStatus.Off, Problem: null })
            return false;
        Settle(row);
        return true;
    }

    private void Settle(OpRow row)
    {
        switch (_states.GetValueOrDefault(row.Id))
        {
            case { Status: ProtectionStatus.Protected or ProtectionStatus.Observing }:
                row.Set(OpState.Done);
                break;
            case { Status: ProtectionStatus.Error }:
                row.Set(OpState.Fail);
                break;
            case { Problem: GuardProblem.Running }:
                if (row.State is not (OpState.Self or OpState.Left or OpState.Stuck))
                    row.Set(OpState.Open);
                break;
            case { Problem: { } problem }:
                row.Set(OpState.Fail, ProgramsViewModel.ProblemText(problem));
                break;
        }
    }

    // Время на штампе ставится один раз, когда охрана включилась.
    private void Stamp()
    {
        if (HasStamp && _stampTime.Length == 0)
            _stampTime = _time.GetLocalNow().ToString("g", Loc.Culture);
    }
}
