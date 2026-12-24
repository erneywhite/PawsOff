using PawsOff.Core;

namespace PawsOff.App.ViewModels;

/// <summary>Одно уведомление у часов.</summary>
public abstract record Toast;

/// <param name="Event">Последняя запись журнала об этой программе.</param>
public sealed record DeniedItem(MutedProgram Program, string Target, int Count, Guid Event)
{
    public string Name => EventText.FileName(Program.Path);
}

/// <param name="Away">Отказы накопились, пока показывать было нельзя.</param>
public sealed record DeniedToast(IReadOnlyList<DeniedItem> Items, bool Away) : Toast;

public sealed record MutedToast(MutedProgram Program) : Toast;

/// <param name="Name">null, если речь обо всей охране.</param>
public sealed record GuardOnToast(string? Name) : Toast;

/// <param name="Broken">Охрана включена не у всех: «снова включена» говорить нельзя.</param>
/// <param name="Again">Повтор после игры: надо сказать, когда это было.</param>
public sealed record SelfToast(SelfEvent Event, bool Broken = false, bool Again = false) : Toast;

/// <summary>На место приманки начали писать, и первую попытку она отклонила.</summary>
public sealed record DecoyToast(string Name) : Toast;

/// <param name="Problem">null, если причины у программ разные или своих слов для неё нет.</param>
public sealed record FailedToast(IReadOnlyList<string> Ids, IReadOnlyList<string> Names, string? Problem) : Toast;

/// <summary>Окно об ошибке убрали, а охраны всё ещё нет.</summary>
public sealed record StillFailedToast(IReadOnlyList<string> Ids, IReadOnlyList<string> Names) : Toast;

/// <summary>Phoenix запустили без параметра. К файлам служба его не пустила: он вынес бы вход наружу.</summary>
public sealed record PlainStartToast(string Id) : Toast;

/// <summary>Стража не было, пока программа оставалась открытой: её файлы для неё потеряны до перезапуска.</summary>
public sealed record StaleToast(IReadOnlyList<string> Ids, IReadOnlyList<string> Names) : Toast;

/// <summary>Браузер запустил сетевую песочницу, и входы на сайты под охраной не сохранятся.</summary>
public sealed record LosesToast(string Id, string Name) : Toast;

/// <summary>В программе незнакомый плагин, и к её же файлам её не пустили.</summary>
public sealed record PluginToast(string Id, string Name, IReadOnlyList<KnownModule> Plugins) : Toast;

public enum ToastChange { Shown, Bumped, Refreshed, Hidden }

/// <summary>
/// Что, когда и сколько показывать. Уведомление всегда одно: повтор той же программы прибавляет счётчик,
/// другая добавляет строку. Время идёт только в <see cref="Tick"/>, поэтому всё проверяется без окна.
/// </summary>
/// <param name="isBusy">Экран занят игрой или показом: об отказах молчим и потом рассказываем одним уведомлением, а важное показываем сразу и повторяем после.</param>
public sealed class ToastQueue(Func<bool> isBusy)
{
    public static readonly TimeSpan RepairTime = TimeSpan.FromSeconds(15), OverGame = TimeSpan.FromSeconds(15), LongestDenied = TimeSpan.FromSeconds(24);
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(300), LongestStep = TimeSpan.FromSeconds(1);

    // Через них работают воры, поэтому заглушить их нельзя, хотя подпись у них настоящая.
    private static readonly HashSet<string> Loud = new(StringComparer.OrdinalIgnoreCase)
    {
        "powershell.exe", "pwsh.exe", "cmd.exe", "wscript.exe", "cscript.exe", "mshta.exe", "python.exe", "pythonw.exe", "node.exe",
    };

    private sealed class Failure
    {
        public required ProtectedProgramState State { get; set; }
        public TimeSpan Age { get; set; }
        public bool Told { get; set; }

        /// <summary>Показали только поверх игры, после неё повторить.</summary>
        public bool Again { get; set; }
    }

    private readonly Dictionary<string, Failure> _failures = [];
    private readonly Dictionary<Guid, int> _seen = [];
    // shortcut: живёт в памяти окна. Если службу убьют посреди игры, окно откроется заново и об этих отказах
    // расскажет только журнал. Хранить на диске, если на это пожалуются.
    private readonly List<DeniedItem> _waiting = [];
    private readonly Queue<SelfEvent> _self = new();
    // Показаны поверх игры. Она могла закрыть их собой, поэтому после неё повторяем.
    private readonly List<SelfEvent> _again = [];
    private readonly HashSet<Guid> _repeats = [];
    private StillFailedToast? _still;
    private PlainStartToast? _plain;
    private PluginToast? _plugin;
    private LosesToast? _loses;
    private DecoyToast? _decoy;
    private readonly HashSet<string> _toldLoses = [];
    private readonly Dictionary<string, (string Name, bool Told)> _stale = [];
    private bool _resumed;
    private TimeSpan _left, _total, _age, _rest, _overGame;

    public Toast? Current { get; private set; }

    /// <summary>Доля оставшегося времени; null, если уведомление само не уйдёт.</summary>
    public double? Left => _total == TimeSpan.Zero ? null : Math.Clamp(_left / _total, 0, 1);

    /// <summary>Охраны нет дольше, чем нужно на починку: значок у часов красный.</summary>
    public bool IsDown => _failures.Values.Any(IsDue);

    public bool NeedsTick => Current is not null || HasNext || _again.Count > 0 || _failures.Values.Any(f => !f.Told || f.Again);

    /// <summary>Сообщать об обычных отказах.</summary>
    public bool TellDenied { get; set; } = true;

    public IReadOnlyList<MutedProgram> Muted { get; set; } = [];

    public event Action<ToastChange>? Changed;
    public event Action<IReadOnlyList<MutedProgram>>? MutedChanged;

    private bool HasNext => _decoy is not null || _plugin is not null || _loses is not null || _plain is not null || _stale.Values.Any(s => !s.Told) || _still is not null || _self.Count > 0 || _resumed || _waiting.Count > 0;

    public static bool CanMute(MutedProgram program) =>
        // Неподписанный файл по тому же пути может подменить кто угодно.
        program.Publisher is not null && !Loud.Contains(EventText.FileName(program.Path));

    /// <param name="target">Чьи это файлы.</param>
    /// <param name="fresh">Не из старого журнала, который служба присылает при подключении.</param>
    public void Denied(DenialEvent e, string target, bool fresh)
    {
        var before = _seen.GetValueOrDefault(e.Id);
        _seen[e.Id] = e.Attempts;
        var count = e.Attempts - before;
        var program = new MutedProgram(e.Process.ImagePath, e.Process.Publisher);
        if (!fresh || e.Frozen || count <= 0 || !TellDenied || Muted.Any(m => m.Same(program)) || IsPlugin(e) || e.Reason == DenialReason.WrongStart)
            return;

        var item = new DeniedItem(program, target, count, e.Id);
        if (Current is DeniedToast shown && Merge(shown.Items, item) is { } merged)
        {
            Current = shown with { Items = merged };
            Changed?.Invoke(ToastChange.Bumped);
            return;
        }

        if (Merge(_waiting, item) is { } more)
        {
            _waiting.Clear();
            _waiting.AddRange(more);
            return;
        }

        // Об этой записи уже говорили, и уведомление ушло. Дальше она растёт в журнале.
        if (before > 0)
            return;
        if (isBusy() || Current is SelfToast || _self.Count > 0)
            _waiting.Add(item);
        else if (Current is DeniedToast current)
        {
            Current = current with { Items = [.. current.Items, item] };
            _left = _total;
            Changed?.Invoke(ToastChange.Bumped);
        }
        // Ошибка охраны важнее, отказ останется в журнале.
        else if (Current is not (FailedToast or StillFailedToast or PlainStartToast or PluginToast or StaleToast or LosesToast or DecoyToast))
            Show(new DeniedToast([item], false));
    }

    // Об этом отказе говорит своё уведомление, с кнопкой.
    private bool IsPlugin(DenialEvent e) => e.Reason == DenialReason.ForeignModule
        && (Current as PluginToast ?? _plugin)?.Plugins.Any(p => p.Path.Equals(e.Detail, StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>Служба присылает это при каждом запуске программы: её опять не пустили, и человек должен знать почему.</summary>
    public void Plugins(ProtectedProgramState state)
    {
        if (state.NewPlugins.Count == 0)
        {
            if (_plugin?.Id == state.Id)
                _plugin = null;
            if (Current is PluginToast old && old.Id == state.Id)
                Hide();
            return;
        }

        var toast = new PluginToast(state.Id, state.Name, state.NewPlugins);
        if (Current is PluginToast shown && shown.Id == state.Id)
        {
            Show(toast, ToastChange.Refreshed);
            return;
        }

        _plugin = toast;
        if (Current is not (SelfToast or FailedToast or DecoyToast or PluginToast) && !isBusy())
            Next();
    }

    public void Stale(ProtectedProgramState state)
    {
        if (state.Stale)
        {
            if (!_stale.TryAdd(state.Id, (state.Name, false)))
                return;
            if (Current is not (SelfToast or FailedToast or DecoyToast or PluginToast or PlainStartToast) && !isBusy())
                Next();
            return;
        }

        _stale.Remove(state.Id);
        TrimStale();
    }

    /// <summary>О каждом браузере один раз: человек сделать тут может немного, а запускает он его по десять раз на дню.</summary>
    public void Loses(ProtectedProgramState state)
    {
        if (!state.LosesLogins || !_toldLoses.Add(state.Id))
            return;
        _loses = new(state.Id, state.Name);
        if (Current is not (SelfToast or FailedToast or DecoyToast or PluginToast or PlainStartToast or StaleToast) && !isBusy())
            Next();
    }

    /// <summary>Человек как раз ставит программу или переносит папку: сказать надо сразу, пока ошибка на экране.</summary>
    public void DecoyLeft(string name)
    {
        _decoy = new(name);
        if (Current is SelfToast or FailedToast || isBusy())
            return;
        // Эти висят, пока их не уберут, и подождать могут: вернутся следом.
        if (Current is PluginToast or PlainStartToast or StaleToast or LosesToast)
            PutBack();
        Next();
    }

    private void TrimStale()
    {
        if (Current is not StaleToast shown || shown.Ids.All(_stale.ContainsKey))
            return;
        if (shown.Ids.Any(_stale.ContainsKey))
            Show(MakeStale(shown.Ids), ToastChange.Refreshed);
        else
            Hide();
    }

    private StaleToast MakeStale(IEnumerable<string> ids)
    {
        string[] left = [.. ids.Where(_stale.ContainsKey)];
        return new(left, [.. left.Select(id => _stale[id].Name)]);
    }

    public void PlainStart(string id)
    {
        if (Current is PlainStartToast)
            return;
        _plain = new(id);
        if (Current is not (SelfToast or FailedToast or DecoyToast) && !isBusy())
            Next();
    }

    /// <summary>Повторы служба сводит в одну запись с растущим счётчиком, и о каждом говорим заново.</summary>
    public void Self(SelfEvent e, bool fresh)
    {
        var before = _seen.GetValueOrDefault(e.Id);
        _seen[e.Id] = e.Count;
        // О неверном PIN человек знает сам.
        var tell = e.IsAttack && e.Kind != SelfEventKind.WrongPin || e.Kind == SelfEventKind.Resumed;
        if (!fresh || !tell || e.Count <= before || Current is SelfToast now && now.Event.Id == e.Id || _self.Any(s => s.Id == e.Id))
            return;
        if (e.Kind == SelfEventKind.Resumed)
        {
            _resumed = true;
            if (Current is not null || isBusy())
                return;
        }
        else
        {
            _again.RemoveAll(s => s.Id == e.Id);
            _repeats.Remove(e.Id);
            _self.Enqueue(e);
            if (Current is SelfToast)
                return;
        }

        // Ошибку покажем ещё раз следом: её вытеснили, а не прочитали.
        Forget(Current as FailedToast);
        Next();
    }

    public void Program(ProtectedProgramState state)
    {
        if (state.Status == ProtectionStatus.Error)
        {
            if (!_failures.TryGetValue(state.Id, out var known))
                _failures[state.Id] = new() { State = state };
            else
                known.State = state;
            RefreshSelf();
            if (Current is FailedToast shown && shown.Ids.Contains(state.Id) && MakeFailed(shown.Ids) is var now && now.Problem != shown.Problem)
            {
                Current = now;
                Changed?.Invoke(ToastChange.Refreshed);
            }

            return;
        }

        if (!_failures.Remove(state.Id))
            return;
        RefreshSelf();
        var ids = Current switch { FailedToast f => f.Ids, StillFailedToast s => s.Ids, _ => _still?.Ids };
        if (ids?.Contains(state.Id) != true)
            return;
        // Говорим о починке, только если человек видел, что было сломано. Пока чинится не всё, ждём.
        var broken = ids.Where(_failures.ContainsKey).ToArray();
        if (broken.Length > 0)
        {
            if (Current is FailedToast)
                Current = MakeFailed(broken);
            else if (Current is StillFailedToast)
                Current = new StillFailedToast(broken, Names(broken));
            else
                _still = new(broken, Names(broken));
            if (Current is FailedToast or StillFailedToast)
                Changed?.Invoke(ToastChange.Refreshed);
            return;
        }

        _still = null;
        if (Current is FailedToast or StillFailedToast)
            Show(new GuardOnToast(ids.Count == 1 ? state.Name : null), ToastChange.Refreshed);
    }

    /// <summary>Служба прислала всё заново: программ, которых в списке нет, больше не ждём.</summary>
    public void Reset(IReadOnlyList<ProtectedProgramState> programs)
    {
        Keep([.. programs.Select(p => p.Id)]);
        foreach (var program in programs)
            Program(program);
    }

    /// <summary>Остальные больше не под охраной: о них молчим.</summary>
    public void Keep(IReadOnlyCollection<string> ids)
    {
        var gone = _failures.Keys.Except(ids).ToArray();
        foreach (var id in gone)
            _failures.Remove(id);
        foreach (var id in _stale.Keys.Except(ids).ToArray())
            _stale.Remove(id);
        TrimStale();
        RefreshSelf();
        if (_still?.Ids.Intersect(gone).Any() == true)
            _still = null;
        if ((Current switch { FailedToast f => f.Ids, StillFailedToast s => s.Ids, _ => [] }).Intersect(gone).Any())
        {
            // Если сломано что-то ещё, о нём расскажем заново.
            Forget(Current as FailedToast);
            Hide();
        }
    }

    /// <param name="held">На уведомлении мышь или его тянут: время стоит.</param>
    public void Tick(TimeSpan step, bool held)
    {
        // После сна компьютера прошёл час, а человек видел уведомление секунду.
        step = step > LongestStep ? LongestStep : step;
        foreach (var failure in _failures.Values)
            failure.Age += step;

        var busy = isBusy();
        if (!busy)
            AfterGame();
        else if (Current is not (null or SelfToast or FailedToast))
            PutBack();

        if (Current is not (SelfToast or FailedToast) && _failures.Values.Any(f => IsDue(f) && !f.Told))
        {
            var due = _failures.Where(f => IsDue(f.Value)).Select(f => f.Key).ToArray();
            foreach (var id in due)
                _failures[id].Told = true;
            _still = null;
            Show(MakeFailed(due));
            return;
        }

        if (Current is null)
        {
            _rest -= step;
            if (_rest <= TimeSpan.Zero && (!busy || _self.Count > 0))
                Next();
            return;
        }

        if (held)
            return;
        if (busy && (_overGame += step) >= OverGame)
        {
            Postpone();
            return;
        }

        if (_total == TimeSpan.Zero)
            return;
        _left -= step;
        _age += step;
        if (_left <= TimeSpan.Zero || Current is DeniedToast && _age > LongestDenied)
            Hide();
    }

    /// <summary>Убрали крестиком или смахнули. Об ошибке один раз говорим, где она останется видна.</summary>
    public void Dismiss()
    {
        if (Current is FailedToast failed)
            _still = new(failed.Ids, failed.Names);
        Hide();
    }

    /// <summary>Человек нажал кнопку и пошёл смотреть сам, напоминать не о чем.</summary>
    public void Hide()
    {
        if (Current is null)
            return;
        Current = null;
        _rest = Pause;
        Changed?.Invoke(ToastChange.Hidden);
    }

    public void Mute()
    {
        if (Current is not DeniedToast { Items: [var item] } || !CanMute(item.Program))
            return;
        Muted = [.. Muted, item.Program];
        MutedChanged?.Invoke(Muted);
        Show(new MutedToast(item.Program), ToastChange.Refreshed);
    }

    public void Unmute()
    {
        if (Current is not MutedToast muted)
            return;
        Muted = [.. Muted.Where(m => !m.Same(muted.Program))];
        MutedChanged?.Invoke(Muted);
        Hide();
    }

    // После перезапуска службы о сбое узнаём чуть позже, чем об убийстве.
    private void RefreshSelf()
    {
        if (Current is not SelfToast shown || shown.Broken == _failures.Count > 0)
            return;
        Current = shown with { Broken = !shown.Broken };
        Changed?.Invoke(ToastChange.Refreshed);
    }

    private static bool IsDue(Failure f) => f.Age >= RepairTime;

    private string[] Names(IEnumerable<string> ids) => [.. ids.Select(id => _failures[id].State.Name)];

    private FailedToast MakeFailed(IReadOnlyList<string> ids)
    {
        var problems = ids.Select(id => _failures[id].State.Problem).Distinct().ToArray();
        return new(ids, Names(ids), problems is [GuardProblem.NoData or GuardProblem.NoDriver] ? problems[0] : null);
    }

    private void Forget(FailedToast? toast)
    {
        foreach (var id in toast?.Ids ?? [])
            if (_failures.TryGetValue(id, out var failure))
                failure.Told = false;
    }

    // Началась игра: недочитанное расскажем после неё.
    private void PutBack()
    {
        if (Current is DeniedToast denied)
            _waiting.InsertRange(0, denied.Items);
        _plain ??= Current as PlainStartToast;
        _plugin ??= Current as PluginToast;
        _loses ??= Current as LosesToast;
        _decoy ??= Current as DecoyToast;
        foreach (var id in (Current as StaleToast)?.Ids ?? [])
            _stale[id] = _stale[id] with { Told = false };
        Hide();
    }

    // Поверх игры важное висит недолго и освобождает угол экрана. Убранное руками не повторяем: его видели.
    private void Postpone()
    {
        if (Current is SelfToast self)
            _again.Add(self.Event);
        foreach (var id in (Current as FailedToast)?.Ids ?? [])
            _failures[id].Again = true;
        Hide();
    }

    private void AfterGame()
    {
        // Игру закрыли, пока уведомление висело: даём ему полное время.
        if (_overGame > TimeSpan.Zero && Current is SelfToast)
            _left = _total;
        _overGame = TimeSpan.Zero;
        foreach (var e in _again)
        {
            _repeats.Add(e.Id);
            _self.Enqueue(e);
        }

        _again.Clear();
        foreach (var failure in _failures.Values.Where(f => f.Again))
            failure.Again = failure.Told = false;
    }

    private void Next()
    {
        if (_self.TryDequeue(out var self))
            Show(new SelfToast(self, _failures.Count > 0, _repeats.Remove(self.Id)));
        else if (_decoy is { } decoy)
        {
            _decoy = null;
            Show(decoy);
        }
        else if (_plugin is { } plugin)
        {
            _plugin = null;
            Show(plugin);
        }
        else if (_loses is { } loses)
        {
            _loses = null;
            Show(loses);
        }
        else if (_plain is { } plain)
        {
            _plain = null;
            Show(plain);
        }
        else if (_stale.Values.Any(s => !s.Told))
        {
            // Вместе с теми, что сейчас на экране. Убранные руками не возвращаем.
            string[] ids = [.. _stale.Where(s => !s.Value.Told || (Current as StaleToast)?.Ids.Contains(s.Key) == true).Select(s => s.Key)];
            foreach (var id in ids)
                _stale[id] = _stale[id] with { Told = true };
            Show(MakeStale(ids));
        }
        else if (_still is { } still)
        {
            _still = null;
            Show(still);
        }
        else if (_waiting.Count > 0)
        {
            DeniedItem[] items = [.. _waiting];
            _waiting.Clear();
            Show(new DeniedToast(items, true));
        }
        else if (_resumed)
        {
            _resumed = false;
            Show(new GuardOnToast(null));
        }
    }

    /// <summary>Сколько висит уведомление; 0, если само не уходит.</summary>
    public static int Seconds(Toast toast) => toast switch
    {
        DeniedToast => 10,
        DecoyToast => 20,
        MutedToast or StillFailedToast => 8,
        GuardOnToast => 6,
        SelfToast => 15,
        _ => 0,
    };

    private void Show(Toast toast, ToastChange change = ToastChange.Shown)
    {
        Current = toast;
        _left = _total = TimeSpan.FromSeconds(Seconds(toast));
        _age = _overGame = TimeSpan.Zero;
        Changed?.Invoke(change);
    }

    private static List<DeniedItem>? Merge(IEnumerable<DeniedItem> items, DeniedItem item)
    {
        var list = items.ToList();
        var index = list.FindIndex(i => i.Program.Same(item.Program) && i.Target == item.Target);
        if (index < 0)
            return null;
        list[index] = item with { Count = list[index].Count + item.Count };
        return list;
    }
}
