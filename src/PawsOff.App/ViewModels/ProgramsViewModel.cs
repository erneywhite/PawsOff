using PawsOff.Core;
using PawsOff.Core.Catalog;

namespace PawsOff.App.ViewModels;

/// <summary>Строка левого списка на вкладке «Программы».</summary>
public abstract record ListRow;

public sealed record GroupRow(string Key, string Title, string Count, bool IsOpen) : ListRow
{
    public override string ToString() => $"{Title}, {Count}";
}

public sealed record NoteRow(string Title) : ListRow
{
    public override string ToString() => Title;
}

/// <param name="Lock">"closed" закрыто, "open" должно быть закрыто, но нет, пусто без замка.</param>
public sealed record ItemRow(string Id, string Name, ProgramIcon Icon, string Mark, string Lock) : ListRow
{
    public override string ToString() => Mark.Length > 0 ? $"{Name}, {Mark}"
        : Lock.Length > 0 ? $"{Name}, {Loc.T(Lock == "closed" ? "Protection_Protected" : "Protection_Off")}" : Name;
}

public sealed record SkippedRow(string Id, string Name, ProgramIcon Icon, string Since)
{
    public string Tip => $"{Loc.T("Programs_Guard")}: {Name}";
    public override string ToString() => $"{Name}, {Since}";
}

/// <summary>Чем рисовать значок: настоящий из exe, а если его нет, свой рисунок.</summary>
public sealed record ProgramIcon(string? Exe, bool IsKey);

public sealed record Fact(string Name, string Value, bool IsCode = false)
{
    public override string ToString() => $"{Name}: {Value}";
}

/// <summary>Правая часть вкладки: разбор одной программы.</summary>
public sealed record ProgramPage
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public ProgramIcon? Icon { get; init; }
    public string Status { get; init; } = "";
    public bool IsBad { get; init; }
    public string Say { get; init; } = "";
    public bool HasSay => Say.Length > 0;
    public bool HasChoice { get; init; }
    public bool IsGuard { get; init; }
    public bool IsSkip { get; init; }
    /// <summary>Отказ отмечен, но PIN ещё не ввели.</summary>
    public bool IsMarked { get; init; }
    public bool NeedsPin { get; init; }
    public string GuardTitle { get; init; } = "";
    public string SkipTitle { get; init; } = "";
    public string GuardNote { get; init; } = "";
    public string SkipNote { get; init; } = "";
    public IReadOnlyList<Fact> Facts { get; init; } = [];
    public string Tail { get; init; } = "";
    public bool HasTail => Tail.Length > 0;

    /// <summary>Программу не пустил из-за нового плагина, и человек ещё не ответил.</summary>
    public string PluginSay { get; init; } = "";
    public string PluginMine { get; init; } = "";
    public bool HasPlugin => PluginSay.Length > 0;
    /// <summary>Предложение стереть данные старой программы.</summary>
    public string ClearSay { get; init; } = "";
    public string ClearButton => Loc.T("Clear_Button");
    public bool HasClear => ClearSay.Length > 0;
    /// <summary>Программа держит папку, и я могу перезапустить её сам.</summary>
    public string RestartSay { get; init; } = "";
    public string RestartButton { get; init; } = "";
    public bool HasRestart => RestartSay.Length > 0;
    /// <summary>Ждём, пока программа выйдет: её окна могут закрыть в любую минуту.</summary>
    public bool IsWaiting { get; init; }
    public bool HasPaw { get; init; }
}

public sealed record SkipItem(string Id, string Name);

/// <summary>Вкладка «Программы»: что нашёл, что сторожу и что человек решил.</summary>
/// <param name="guard">Попросить службу сторожить программу.</param>
/// <param name="askSkip">Спросить PIN и снять охрану со всех отмеченных.</param>
/// <param name="search">Попросить службу поискать заново.</param>
/// <param name="keep">Согласиться, что программа переехала.</param>
/// <param name="askClear">Спросить PIN и стереть данные старой программы.</param>
/// <param name="discord">Какой Discord сейчас стоит.</param>
/// <param name="askTrust">Спросить PIN и признать плагины своими.</param>
/// <param name="restart">Выключить программу, которая держит папку, и запустить снова.</param>
public sealed class ProgramsViewModel(
    Func<string, Task<GuardActionResult>>? guard = null, Action<IReadOnlyList<SkipItem>>? askSkip = null,
    Action? search = null, TimeProvider? time = null, Func<string, Task<GuardActionResult>>? keep = null,
    Action<Views.PinRequest>? askTrust = null, Func<Backend.DiscordClient?>? discord = null, Action<string>? askClear = null, Backend.IProgramRestart? restart = null) : ViewModelBase
{
    private const string Unknown = "Unknown", Harmless = "Harmless";
    private static readonly TimeSpan SearchEvery = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly HashSet<string> _open = [nameof(ProtectionLevel.Must), nameof(ProtectionLevel.Strong)];
    private readonly HashSet<string> _marked = [];
    private Dictionary<string, ProtectedProgramState> _states = [];
    private Dictionary<string, string> _names = [];
    private ProgramList? _list;
    private DateTimeOffset _searched = DateTimeOffset.MinValue;
    private string? _selected;
    private string? _busy;
    private string? _clearFailed;
    private (string Id, string Text)? _failed;
    private bool _refusals;
    private string? _restarting;
    // Чей перезапуск не помог и что об этом сказать.
    private (string Id, string Say)? _stubborn;
    private (string Id, bool Hidden) _hidden;

    /// <summary>Сколько ждать, пока страж закроет папку после выхода программы.</summary>
    public TimeSpan CloseTimeout { get; init; } = TimeSpan.FromSeconds(12);

    public IReadOnlyList<ListRow> Rows { get; private set; } = [];
    public IReadOnlyList<SkippedRow> Skipped { get; private set; } = [];
    public ProgramPage? Page { get; private set; }

    /// <summary>Справа открыт список отказов, а не программа.</summary>
    public bool IsRefusals => _refusals;
    public bool IsProgram => !_refusals && Page is not null;
    public bool HasNoSkipped => Skipped.Count == 0;
    public int SkippedCount => Skipped.Count;
    public bool IsLoading => _list is null;

    /// <summary>Переехавшие программы: новое место уже сторожу, но человек ещё не ответил.</summary>
    public IReadOnlyList<SkipItem> Moved { get; private set; } = [];

    /// <summary>Программы, про которые человек ещё ничего не решил, переехавшие первыми.</summary>
    public IReadOnlyList<SkipItem> Undecided { get; private set; } = [];

    public bool HasMarked => _marked.Count > 0;
    public string NextName { get; private set; } = "";
    public bool HasNext => NextName.Length > 0;
    public bool HasBar => HasMarked || HasNext;
    public string BarText => HasMarked ? Loc.F("Programs_Marked", _marked.Count) : Loc.F("Programs_Left", Undecided.Count);
    public string NextText => Loc.F("Programs_Next", NextName);

    public ItemRow? SelectedRow => _refusals ? null : Rows.OfType<ItemRow>().FirstOrDefault(r => r.Id == _selected);

    /// <summary>Искать заново, если искали давно. Поиск обходит папки, поэтому не на каждый щелчок.</summary>
    public void Refresh()
    {
        var now = _time.GetUtcNow();
        if (now - _searched < SearchEvery)
            return;
        _searched = now;
        search?.Invoke();
    }

    /// <summary>Связь пропала: что под охраной, мы больше не знаем.</summary>
    public void Forget()
    {
        _list = null;
        _searched = DateTimeOffset.MinValue;
        _marked.Clear();
        _failed = null;
        _busy = null;
        Build();
    }

    public void Load(ProgramList list, IReadOnlyDictionary<string, ProtectedProgramState> states)
    {
        _list = list;
        _names = Names(list.Programs);
        // Отмеченное могло исчезнуть или уже быть снято.
        _marked.RemoveWhere(id => list.Programs.FirstOrDefault(p => p.Id == id) is not { } card || card.Choice == ProgramChoice.Skip);
        Update(states);
    }

    public void Update(IReadOnlyDictionary<string, ProtectedProgramState> states)
    {
        _states = new(states);
        Build();
    }

    /// <summary>Снаружи изменилось то, что написано на странице.</summary>
    public void Redraw() => Build();

    public void Select(string id)
    {
        if (id == _selected && !_refusals)
            return;
        (_selected, _refusals, _failed, _clearFailed, _stubborn) = (id, false, null, null, null);
        Build();
    }

    public void ShowRefusals()
    {
        _refusals = true;
        Build();
    }

    public void Toggle(string group)
    {
        if (!_open.Remove(group))
            _open.Add(group);
        Build();
    }

    public void Next()
    {
        if (NextId() is { } id)
            Select(id);
    }

    /// <summary>Открыть то, ради чего нажали на шапку: сначала сломанное, потом нерешённое.</summary>
    public void ShowTrouble()
    {
        if ((_states.Values.FirstOrDefault(s => s.Status != ProtectionStatus.Protected)?.Id ?? Undecided.FirstOrDefault()?.Id) is { } id)
            Select(id);
    }

    public async Task GuardAsync(string id)
    {
        // Папка ещё закрыта, а человек передумал: службу спрашивать не о чем.
        var unmarked = _marked.Remove(id);
        var act = guard;
        if (Card(id) is { Choice: ProgramChoice.Guard } card)
            act = card.Move is not null && !unmarked ? keep : null;
        if (act is null)
        {
            Build();
            return;
        }

        if (_busy is not null)
        {
            Build();
            return;
        }

        (_busy, _failed) = (id, null);
        Build();
        var result = await act(id);
        _busy = null;
        if (!result.Success)
            _failed = (id, ProblemText(result.Error));
        Build();
    }

    public void Mark(string id)
    {
        if (id != _busy && Card(id) is { CanChoose: true } card && card.Choice != ProgramChoice.Skip)
            _marked.Add(id);
        Build();
    }

    public void AskTrust()
    {
        if (Page is { HasPlugin: true } page && _states.GetValueOrDefault(page.Id) is { NewPlugins.Count: > 0 } state)
            askTrust?.Invoke(new(state.Id, state.Name, state.NewPlugins));
    }

    public void AskClear()
    {
        if (Page is not { HasClear: true } page)
            return;
        // Открытый Discord тут же записал бы всё обратно, и страж откажет.
        _clearFailed = discord?.Invoke() is { IsOpen: true } ? "Clear_QuitFirst" : null;
        Build();
        if (_clearFailed is null)
            askClear?.Invoke(page.Id);
    }

    /// <summary>Данные стёрты, а папку старого клиента удалить не вышло.</summary>
    public void ClearLeftClient()
    {
        _clearFailed = "Clear_ClientLeft";
        Build();
    }

    // Пока у Phoenix нет своего входа, здесь лежит единственный.
    private string ClearSayOf(ProgramCard card, ProtectedProgramState? state, Backend.DiscordClient? client)
    {
        if (card.Id != "discord" || state is not { Status: ProtectionStatus.Protected } || client is not { IsPhoenix: true } || !state.Leftovers && !client.HasOld
            || _states.GetValueOrDefault(Backend.PhoenixStart.Id) is not { Status: ProtectionStatus.Protected, HasLogin: true })
            return "";
        return (_clearFailed is { } failed ? Loc.T(failed) + "\n\n" : "") + Loc.T(client.HasOld ? "Clear_Say" : "Clear_SayData");
    }

    public void AskSkip()
    {
        if (_marked.Count > 0)
            askSkip?.Invoke([.. _marked.Select(id => new SkipItem(id, Name(id)))]);
    }

    /// <summary>Не закрыли ли у программы последнее окно. Об этом никто не сообщает, поэтому смотрим сами.</summary>
    public async Task LookAsync()
    {
        if (restart is null || _restarting is not null || Page is not { IsWaiting: true } page || Card(page.Id) is not { } card)
            return;
        var hidden = await Task.Run(() => restart.IsHidden(card));
        if (Page is { IsWaiting: true } now && now.Id == card.Id && _restarting is null && _hidden != (card.Id, hidden))
        {
            _hidden = (card.Id, hidden);
            Build();
        }
    }

    public async Task RestartAsync()
    {
        if (restart is null || _restarting is not null || Page is not { HasRestart: true } page || Card(page.Id) is not { } card)
            return;
        (_restarting, _stubborn) = (card.Id, null);
        Build();
        var say = "Restart_Failed";
        try
        {
            if (await restart.QuitAsync(card) is { } again)
            {
                say = "Restart_NotLocked";
                for (var left = CloseTimeout; left > TimeSpan.Zero && _states.GetValueOrDefault(card.Id) is { Status: ProtectionStatus.Off }; left -= TimeSpan.FromMilliseconds(100))
                    await Task.Delay(100);
                // Мы её выключили, нам и включать, даже если папка не закрылась.
                again();
            }
        }
        // Любая ошибка: иначе карточка так и осталась бы с надписью «Перезапускаю».
        catch (Exception)
        {
        }

        _restarting = null;
        if (_states.GetValueOrDefault(card.Id) is { Status: ProtectionStatus.Off })
            _stubborn = (card.Id, say);
        Build();
        await LookAsync();
    }

    /// <summary>Причина словами, если для неё есть строка; остальное приходит от службы готовым текстом.</summary>
    /// <param name="openAs">См. <see cref="ProtectedProgramState.OpenAs"/>.</param>
    public static string ProblemText(string? problem, string? openAs = null) =>
        problem == GuardProblem.Running && openAs is not null ? Loc.F("Problem_RunningAs", openAs) : problem is null ? Loc.T("Problem_Unknown") : GuardProblem.All.Contains(problem) ? Loc.T("Problem_" + problem) : problem;

    public static string StaleText(ProtectedProgramState state) => state.OpenAs is { } name ? Loc.F("Problem_StaleAs", name) : Loc.T("Problem_Stale");

    private ProgramCard? Card(string? id) => _list?.Programs.FirstOrDefault(p => p.Id == id);
    private string Name(string id) => _names.GetValueOrDefault(id, id);
    private static string OtherId(OtherProgram p) => $"?{p.Name}|{p.Folder}|{p.Publisher}";
    internal static ProgramIcon IconOf(ProgramCard card) => new(card.ExePath, card.Kind == ProgramKind.Ssh);

    /// <summary>Копии отличаем диском, а если диск тот же, папкой.</summary>
    internal static Dictionary<string, string> Names(IReadOnlyList<ProgramCard> cards)
    {
        var names = new Dictionary<string, string>();
        foreach (var card in cards)
        {
            var name = card.Name;
            if (card.Copy && card.Places is [{ Length: > 2 } place, ..])
            {
                name = Loc.F("Programs_CopyOn", card.Name, place[..2]);
                if (names.ContainsValue(name) || cards.Any(c => c.Name == card.Name && !c.Copy && c.Places is [var first, ..] && first.StartsWith(place[..2], StringComparison.OrdinalIgnoreCase)))
                    name = Loc.F("Programs_CopyIn", card.Name, EventText.FileName(Path.GetDirectoryName(place) ?? place));
            }

            names[card.Id] = name;
        }

        return names;
    }

    private string? NextId() => Undecided.FirstOrDefault(p => _refusals || p.Id != _selected)?.Id;

    private void Build()
    {
        var programs = _list?.Programs ?? [];
        var others = _list?.Others ?? [];
        Moved = [.. programs.Where(p => p.Move is not null && !_marked.Contains(p.Id)).Select(p => new SkipItem(p.Id, Name(p.Id)))];
        Undecided = [.. Moved, .. programs.Where(p => p is { Choice: ProgramChoice.Undecided, CanChoose: true } && !_marked.Contains(p.Id))
            .Select(p => new SkipItem(p.Id, Name(p.Id)))];
        Skipped = [.. programs.Where(p => p.Choice == ProgramChoice.Skip).Select(p => new SkippedRow(p.Id, Name(p.Id), IconOf(p),
            p.Since is { } since ? Loc.F("Programs_Since", since.ToLocalTime().ToString("M", Loc.Culture)) : ""))];

        if (_list is not null && Card(_selected) is null && others.All(o => OtherId(o) != _selected))
            _selected = Undecided.FirstOrDefault()?.Id ?? programs.FirstOrDefault(p => p.Choice == ProgramChoice.Guard)?.Id
                ?? programs.FirstOrDefault()?.Id ?? others.Select(OtherId).FirstOrDefault();

        var rows = BuildRows(programs, others).ToArray();
        // Список целиком, только если изменилось видимое: иначе на каждое событие слетала бы прокрутка.
        if (!rows.SequenceEqual(Rows))
            Rows = rows;
        NextName = NextId() is { } next ? Name(next) : "";
        Page = _list is null ? null : Card(_selected) is { } card ? CardPage(card)
            : others.FirstOrDefault(o => OtherId(o) == _selected) is { } other ? OtherPage(other) : null;
        Raise();
    }

    private IEnumerable<ListRow> BuildRows(IReadOnlyList<ProgramCard> programs, IReadOnlyList<OtherProgram> others)
    {
        foreach (var level in Enum.GetValues<ProtectionLevel>())
        {
            var all = programs.Where(p => p.Level == level && p.Choice != ProgramChoice.Skip).ToArray();
            if (all.Length == 0)
                continue;
            var open = _open.Contains(level.ToString());
            yield return new GroupRow(level.ToString(), Loc.T("Level_" + level),
                level == ProtectionLevel.Must ? Loc.F("Programs_Of", all.Count(IsClosed), all.Length) : all.Length.ToString(Loc.Culture), open);
            if (!open)
                continue;
            foreach (var p in all.Where(p => p.Ready))
                yield return new ItemRow(p.Id, Name(p.Id), IconOf(p), Mark(p), LockOf(p));
            foreach (var group in all.Where(p => !p.Ready).GroupBy(NoteOf).OrderByDescending(g => g.Key == "Programs_Soon"))
            {
                yield return new NoteRow(Loc.T(group.Key));
                foreach (var p in group)
                    yield return new ItemRow(p.Id, Name(p.Id), IconOf(p), "", "");
            }
        }

        foreach (var (key, known) in new[] { (Unknown, false), (Harmless, true) })
        {
            var all = others.Where(o => o.Known == known).ToArray();
            if (all.Length == 0)
                continue;
            yield return new GroupRow(key, Loc.T("Level_" + key), all.Length.ToString(Loc.Culture), _open.Contains(key));
            if (_open.Contains(key))
            {
                foreach (var o in all)
                    yield return new ItemRow(OtherId(o), o.Name, new(null, false), "", "");
            }
        }

        string Mark(ProgramCard p) => _marked.Contains(p.Id) ? Loc.T("Programs_NeedsPin")
            : p.Move is not null ? Loc.T("Programs_Undecided") : p.Choice == ProgramChoice.Guard ? "" : p.CanChoose ? Loc.T("Programs_Undecided") : Loc.T("Programs_NoLogin");
        string LockOf(ProgramCard p) => _marked.Contains(p.Id) || p.Choice != ProgramChoice.Guard ? ""
            : IsClosed(p) ? "closed" : "open";
    }

    internal static string NoteOf(ProgramCard p) => p.Rivals.Count > 0 ? "Programs_Rivals" : p.NoSignature ? "Programs_NoSignature" : p.Barrier is { } why ? "Programs_" + why : "Programs_Soon";

    private bool IsClosed(ProgramCard p) => p.Choice == ProgramChoice.Guard
        && _states.GetValueOrDefault(p.Id)?.Status is null or ProtectionStatus.Protected;

    private ProgramPage CardPage(ProgramCard card)
    {
        var marked = _marked.Contains(card.Id);
        var guarded = card.Choice == ProgramChoice.Guard;
        var state = guarded ? _states.GetValueOrDefault(card.Id) : null;
        var problem = state is { Status: not ProtectionStatus.Protected } ? state.Problem : null;
        var waits = state is { Status: ProtectionStatus.Off, Problem: GuardProblem.Running };
        var bad = state is { Status: not ProtectionStatus.Protected };
        var moved = card.Move is not null && !marked;
        // О программе, которая держит эту же папку под другим именем, перезапуск ничего не знает.
        var stuck = waits && !marked && !moved && state?.OpenAs is null;
        var hidden = stuck && _hidden == (card.Id, true);
        var restarting = _restarting == card.Id;
        var restarts = stuck && _restarting is null && restart is not null && (hidden || card.Kind != ProgramKind.Browser && restart.Knows(card));
        var facts = new List<Fact>();
        if (_failed is { } failed && failed.Id == card.Id)
            facts.Add(new(Loc.T("Detail_Problem"), failed.Text));
        else if (problem is not null && !(moved && waits))
            facts.Add(new(Loc.T("Detail_Problem"), stuck && _stubborn is { } stubborn && stubborn.Id == card.Id && !restarting ? Loc.T(stubborn.Say) : hidden ? Loc.T("Problem_Hidden") : ProblemText(problem, state?.OpenAs)));
        if (state is { Stale: true, Status: ProtectionStatus.Protected })
            facts.Add(new(Loc.T("Detail_Problem"), StaleText(state)));
        var client = card.Id is Backend.DiscordClient.Id or Backend.PhoenixStart.Id ? discord?.Invoke() : null;
        // PTB и Canary ставятся отдельно, и что с обычным клиентом, им неважно.
        if (card.Kind == ProgramKind.Discord && card.Id is not (Backend.DiscordClient.Id or Backend.PhoenixStart.Id))
            facts.Add(new(Loc.T("Detail_Loose"), Loc.T("Client_LooseScripts")));
        if (client is not null)
            facts.AddRange(client.Facts(card.Id, empty: state is { Leftovers: false, Status: ProtectionStatus.Protected }));
        if (state is { LosesLogins: true, Status: ProtectionStatus.Protected })
            facts.Add(new(Loc.T("Detail_Problem"), Loc.T("Problem_Loses")));
        if (card is { IsFork: true, Ready: true })
            facts.Add(new(Loc.T("Detail_Fork"), Loc.T(card.Publisher is null ? "Fork_NoSignature" : "Fork_Signed")));
        // Без подписи то же самое уже сказано внизу страницы.
        if (state?.Loose == true || !card.NoSignature && card.Rivals.Count == 0 && card.Kind == ProgramKind.Browser && card.ExePath is { } exe && !ExeMask.IsForAll(exe))
            facts.Add(new(Loc.T("Detail_Loose"), Loc.T("Problem_Loose")));
        facts.Add(new(Loc.T("Detail_Risk"), Loc.T("Risk_" + card.Kind)));
        if (card.Places.Count > 0)
            facts.Add(new(Loc.T("Detail_Places"), string.Join('\n', card.Places.Select(EventText.ShortFolder)), IsCode: true));
        if (card.Rivals.Count > 0)
            facts.Add(new(Loc.T("Detail_Rivals"), string.Join('\n', card.Rivals.Select(EventText.ShortFolder)), IsCode: true));
        if (card.Move is { } move)
            facts.Add(new(Loc.T("Detail_Was"), EventText.ShortFolder(move.From), IsCode: true));
        if (card.Unclear is { } unclear)
            facts.Add(new(Loc.T("Detail_Unclear"), EventText.ShortFolder(unclear), IsCode: true));
        if (card.Rivals.Count == 0 && card.Publisher is { } publisher)
            facts.Add(new(Loc.T("Detail_Publisher"), publisher));
        if (state is { Plugins.Count: > 0 })
            facts.Add(new(Loc.T("Detail_Plugins"), string.Join('\n', state.Plugins.Select(EventText.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Select(EventText.Visible)), IsCode: true));
        var fresh = state?.NewPlugins ?? [];

        return new()
        {
            Id = card.Id,
            Name = Name(card.Id),
            Icon = IconOf(card),
            IsBad = bad && !marked,
            Status = card.Rivals.Count > 0 ? Loc.T("Page_Rivals")
                : card.NoSignature ? Loc.T("Page_NoSignature")
                : !card.Ready ? Loc.T(card.Barrier is { } why ? "Page_" + why : "Page_Soon")
                : !card.CanChoose ? Loc.T("Page_NoLogin")
                : _busy == card.Id ? Loc.T("Page_Busy")
                : marked ? Loc.T("Page_Marked")
                : moved && (waits || !bad) ? Loc.T(waits ? "Page_MovedOpen" : "Page_Moved")
                : waits && restarting ? Loc.T("Page_Restarting")
                : waits ? Loc.T(hidden ? "Page_Hidden" : "Page_Waits")
                : bad ? Loc.T(state!.Status == ProtectionStatus.Error ? "Page_Failed" : "Page_Open")
                : guarded ? Loc.T("Page_Guarded")
                : card.Choice == ProgramChoice.Skip ? Loc.T("Page_Skipped") : Loc.T("Page_Undecided"),
            Say = card.Ready && !card.CanChoose ? Loc.T("Page_NoLoginSay") : "",
            HasChoice = card.CanChoose,
            GuardTitle = Loc.T(card.Move is null ? "Programs_Guard" : "Move_Keep"),
            SkipTitle = Loc.T(card.Move is null ? "Programs_Skip" : "Move_Back"),
            IsGuard = (guarded && !moved || _busy == card.Id) && !marked,
            IsSkip = card.Choice == ProgramChoice.Skip && _busy != card.Id || marked,
            IsMarked = marked,
            NeedsPin = card.Choice != ProgramChoice.Skip,
            GuardNote = moved ? Loc.F(waits ? "Move_KeepOpenNote" : "Move_KeepNote", card.Name) : Loc.T(marked && guarded ? "Choice_GuardStill" : guarded && !bad ? "Choice_GuardOn" : "Choice_GuardOff"),
            SkipNote = moved ? Loc.T(waits ? "Move_BackOpenNote" : "Move_BackNote") : Loc.T(card.Choice == ProgramChoice.Skip ? "Choice_SkipOn" : marked ? "Choice_SkipMarked" : "Choice_SkipOff"),
            Facts = facts,
            ClearSay = marked ? "" : ClearSayOf(card, state, client),
            PluginSay = fresh.Count == 0 ? "" : fresh is [{ IsCode: true }] ? Loc.F("Page_Code", card.Name) : Loc.F(fresh.Count == 1 ? "Page_Plugin" : "Page_Plugins", string.Join(", ", fresh.Select(p => EventText.Visible(EventText.FileName(p.Path)))), card.Name),
            IsWaiting = stuck,
            RestartSay = restarts ? Loc.T(!hidden ? "Restart_Say" : card.Kind == ProgramKind.Discord ? "Restart_SayCall" : "Restart_SayHidden") : "",
            RestartButton = Loc.F("Wiz_RestartOne", card.Name),
            PluginMine = Loc.T(fresh is [{ IsCode: true }] ? "Code_Mine" : fresh.Count == 1 ? "Plugin_Mine" : "Plugin_MineMany"),
            Tail = card.Ready ? "" : Loc.T(card.Rivals.Count > 0 ? "Page_RivalsTail" : !card.NoSignature ? card.Barrier is { } wall ? $"Page_{wall}Tail" : "Page_SoonTail" : card.ExePath is { } place && ExeMask.IsForAll(place) ? "Page_NoUacTail" : "Page_NoSignatureTail"),
            HasPaw = guarded && !bad && !marked && !moved && !HasBar && fresh.Count == 0,
        };
    }

    private static ProgramPage OtherPage(OtherProgram p)
    {
        List<Fact> facts = [];
        if (!p.Known)
        {
            facts.Add(new(Loc.T("Detail_OtherPublisher"), p.Publisher ?? Loc.T("Field_NoData")));
            if (p.Folder is { } folder)
                facts.Add(new(Loc.T("Detail_Folder"), EventText.ShortFolder(folder), IsCode: true));
        }

        return new()
        {
            Id = OtherId(p),
            Name = p.Name,
            Icon = new(null, false),
            Status = Loc.T(p.Known ? "Page_Harmless" : "Page_Unknown"),
            Say = Loc.T(p.Known ? "Page_HarmlessSay" : "Page_UnknownSay"),
            Facts = facts,
        };
    }
}
