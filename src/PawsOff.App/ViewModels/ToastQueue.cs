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

/// <summary>Одна или несколько одинаковых попыток убрать сторожа.</summary>
public sealed record Attack(SelfEvent Event, int Count = 1)
{
    public bool Same(Attack other) => Event.Id == other.Event.Id || Event.Kind == other.Event.Kind && Event.By?.Path == other.Event.By?.Path;
}

/// <param name="Broken">Охрана включена не у всех: «снова включена» говорить нельзя.</param>
/// <param name="Again">Повтор после игры: надо сказать, когда это было.</param>
public sealed record SelfToast(IReadOnlyList<Attack> Attacks, bool Broken = false, bool Again = false) : Toast
{
    public SelfToast(SelfEvent e, bool broken = false, bool again = false) : this([new Attack(e)], broken, again) { }
}

/// <summary>На место приманки начали писать, и первую попытку она отклонила.</summary>
public sealed record DecoyToast(string Name, string? By = null) : Toast;

/// <param name="Problem">null, если причины у программ разные или своих слов для неё нет.</param>
public sealed record FailedToast(IReadOnlyList<string> Ids, IReadOnlyList<string> Names, string? Problem) : Toast
{
    /// <summary>На сторожа ещё и напали: отдельной карточкой это закрыло бы собой ошибку.</summary>
    public IReadOnlyList<Attack> Attacks { get; init; } = [];
}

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

/// <summary>Вышла новая версия.</summary>
public sealed record UpdateToast(string Version) : Toast;

/// <summary>Returned: снова то, что человек уже видел, вслух о нём не говорим.</summary>
public enum ToastChange { Shown, Bumped, Refreshed, Returned, Hidden }

/// <summary>
/// Что, когда и сколько показывать. Карточка всегда одна: повтор прибавляет счётчик, похожее добавляет строку,
/// а кому уступить, решает <see cref="Level"/>. Время идёт только в <see cref="Tick"/>, поэтому всё проверяется без окна.
/// </summary>
/// <param name="clock">Идёт и тогда, когда показывать нечего и <see cref="Tick"/> не зовут. По умолчанию то же время, что в нём.</param>
/// <param name="isBusy">Экран занят игрой или показом: об отказах молчим и потом рассказываем одним уведомлением, а важное показываем сразу и повторяем после.</param>
public sealed partial class ToastQueue(Func<bool> isBusy, Func<TimeSpan>? clock = null)
{
    private TimeSpan Now => clock?.Invoke() ?? _now;

    public static readonly TimeSpan RepairTime = TimeSpan.FromSeconds(15), OverGame = TimeSpan.FromSeconds(15), LongestDenied = TimeSpan.FromSeconds(24);
    /// <summary>Столько висит уведомление без таймера, пока под ним кто-то ждёт. Обычный отказ ждёт дольше: решать в нём нечего.</summary>
    public static readonly TimeSpan Turn = TimeSpan.FromSeconds(15), DeniedTurn = TimeSpan.FromSeconds(60);
    /// <summary>Дольше мышь на карточке важного не задержит: поставить туда курсор может и чужая программа.</summary>
    public static readonly TimeSpan LongestHold = TimeSpan.FromSeconds(3);
    /// <summary>Потом ошибки установщика на экране уже нет, и советовать повторить поздно.</summary>
    public static readonly TimeSpan DecoyLives = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(300), LongestStep = TimeSpan.FromSeconds(1),
        LongestSelf = TimeSpan.FromSeconds(45), ForgedAgain = TimeSpan.FromMinutes(1);

    // Через них работают воры, поэтому заглушить их нельзя, хотя подпись у них настоящая.
    private static readonly HashSet<string> Loud = new(StringComparer.OrdinalIgnoreCase)
    {
        "powershell.exe", "pwsh.exe", "cmd.exe", "wscript.exe", "cscript.exe", "mshta.exe", "python.exe", "pythonw.exe", "node.exe",
    };

    /// <summary>
    /// Важность, меньше значит важнее. Более важное перебивает, равное ждёт. Новому виду уведомлений хватит места здесь,
    /// в <see cref="Waiting"/>, <see cref="Take"/> и <see cref="PutBack"/>.
    /// </summary>
    public static int Level(Toast toast) => toast switch
    {
        // Сломано прямо сейчас: важнее отбитой атаки.
        FailedToast => 1,
        SelfToast => 2,
        // Нужно, только пока на экране ошибка установщика.
        DecoyToast or SafeSoonToast => 3,
        // Программа не работает, пока человек не ответит.
        PluginToast or PlainStartToast or SafeFailedToast or SafeCheckedToast { Damaged: > 0 } => 4,
        StaleToast or LosesToast or SafeLeftToast or SafeProgramToast => 5,
        DeniedToast => 6,
        GuardOnToast or MutedToast or StillFailedToast or SafeCheckedToast or UpdateToast => 7,
        _ => throw new ArgumentOutOfRangeException(nameof(toast)),
    };

    /// <summary>Сколько висит уведомление; 0, если само не уходит.</summary>
    public static int Seconds(Toast toast) => toast switch
    {
        DecoyToast or SafeProgramToast or UpdateToast => 20,
        SelfToast => 15,
        DeniedToast or SafeCheckedToast { Damaged: 0 } => 10,
        MutedToast or StillFailedToast => 8,
        GuardOnToast => 6,
        _ => 0,
    };

    private sealed class Failure
    {
        public required ProtectedProgramState State { get; set; }
        public TimeSpan Age { get; set; }
        public bool Told { get; set; }

        /// <summary>Показали только поверх игры, после неё повторить.</summary>
        public bool Again { get; set; }
    }

    private sealed class Decoy(string name, string? by)
    {
        public string? By => by;
        public string Name => name;
        public TimeSpan Age { get; set; }
    }

    private readonly Dictionary<string, Failure> _failures = [];
    private readonly Dictionary<Guid, int> _seen = [];
    // shortcut: живёт в памяти окна. Если службу убьют посреди игры, окно откроется заново и об этих отказах
    // расскажет только журнал. Хранить на диске, если на это пожалуются.
    private readonly List<DeniedItem> _denied = [];
    private readonly List<Attack> _attacks = [];
    // Показаны поверх игры. Она могла закрыть их собой, поэтому после неё повторяем.
    private readonly List<Attack> _again = [];
    private readonly HashSet<Guid> _repeats = [];
    private readonly List<Decoy> _decoys = [];
    private readonly List<PluginToast> _plugins = [];
    private readonly List<LosesToast> _loses = [];
    private readonly HashSet<string> _toldLoses = [];
    private readonly Dictionary<string, (string Name, bool Told)> _stale = [];
    // Уже уступали место тем, кто ниже: второй раз по кругу не ходим.
    private readonly HashSet<string> _hadTurn = [];
    private StillFailedToast? _still;
    private GuardOnToast? _on;
    private UpdateToast? _update;
    private bool _plain, _away, _held;
    private TimeSpan _now, _left, _total, _age, _rest, _overGame, _heldFor;
    private TimeSpan? _forgedAt;
    private Decoy? _shownDecoy;

    public Toast? Current { get; private set; }

    /// <summary>Доля оставшегося времени; null, если уведомление само не уйдёт.</summary>
    public double? Left => _total == TimeSpan.Zero ? null : Math.Clamp(_left / _total, 0, 1);

    /// <summary>Охраны нет дольше, чем нужно на починку: значок у часов красный.</summary>
    public bool IsDown => _failures.Values.Any(IsDue);

    public bool NeedsTick => Current is not null || _again.Count > 0 || _failures.Values.Any(f => !f.Told || f.Again) || IsSafeWaiting || Waiting(busy: false).Any();

    /// <summary>Сообщать об обычных отказах.</summary>
    public bool TellDenied { get; set; } = true;

    public IReadOnlyList<MutedProgram> Muted { get; set; } = [];

    public event Action<ToastChange>? Changed;
    public event Action<IReadOnlyList<MutedProgram>>? MutedChanged;

    public static bool CanMute(MutedProgram program) =>
        // Настройки может править любая программа человека, поэтому проверяем и здесь, и при показе.
        // Неподписанный файл по тому же пути может подменить кто угодно.
        program.Publisher is not null && !Loud.Contains(EventText.FileName(program.Path));

    // ---- Что случилось ----

    /// <param name="target">Чьи это файлы.</param>
    /// <param name="fresh">Не из старого журнала, который служба присылает при подключении.</param>
    public void Denied(DenialEvent e, string target, bool fresh)
    {
        var before = _seen.GetValueOrDefault(e.Id);
        _seen[e.Id] = e.Attempts;
        var count = e.Attempts - before;
        var program = new MutedProgram(e.Process.ImagePath, e.Process.Publisher);
        if (!fresh || e.Frozen || count <= 0 || CanMute(program) && (!TellDenied || Muted.Any(m => m.Same(program))) || IsPlugin(e) || e.Reason == DenialReason.WrongStart
            // Инструменты Windows заглядывают в приманки, обходя все папки подряд: хватит строки в журнале.
            || e is { Reason: DenialReason.Decoy, Process.Publisher: { } publisher } && publisher.StartsWith("Microsoft ", StringComparison.Ordinal))
            return;

        var item = new DeniedItem(program, target, count, e.Id);
        if (Current is DeniedToast shown && Merge(shown.Items, item) is { } merged)
        {
            Current = shown with { Items = merged };
            Changed?.Invoke(ToastChange.Bumped);
            return;
        }

        if (Merge(_denied, item) is { } more)
        {
            _denied.Clear();
            _denied.AddRange(more);
            return;
        }

        // Об этой записи уже говорили, и уведомление ушло. Дальше она растёт в журнале. При сбое охраны не до отказов.
        if (before > 0 || Current is FailedToast)
            return;
        if (Current is DeniedToast current && !isBusy())
        {
            Current = current with { Items = [.. current.Items, item] };
            _left = _total;
            Changed?.Invoke(ToastChange.Bumped);
            return;
        }

        _away |= isBusy();
        _denied.Add(item);
        Decide();
    }

    // Об этом отказе говорит своё уведомление, с кнопкой.
    private bool IsPlugin(DenialEvent e) => e.Reason is DenialReason.ForeignModule or DenialReason.AlteredCode
        && (Current is PluginToast shown ? _plugins.Append(shown) : _plugins).Any(t => t.Plugins.Any(p => p.Path.Equals(e.Detail, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Служба присылает это при каждом запуске программы: её опять не пустили, и человек должен знать почему.</summary>
    public void Plugins(ProtectedProgramState state)
    {
        var shown = Current as PluginToast;
        if (shown?.Id != state.Id)
            shown = null;
        var at = _plugins.FindIndex(p => p.Id == state.Id);
        if (state.NewPlugins.Count == 0)
        {
            if (at >= 0)
                _plugins.RemoveAt(at);
            if (shown is not null)
                Hide();
            return;
        }

        var toast = new PluginToast(state.Id, state.Name, state.NewPlugins);
        if ((shown ?? (at >= 0 ? _plugins[at] : null))?.Plugins.SequenceEqual(toast.Plugins) == true)
            return;
        _hadTurn.Remove(Key(toast)!);
        if (shown is not null)
            Show(toast, ToastChange.Refreshed);
        else if (at >= 0)
            _plugins[at] = toast;
        else
            _plugins.Add(toast);
        Decide();
    }

    public void Stale(ProtectedProgramState state)
    {
        if (!state.Stale)
        {
            _stale.Remove(state.Id);
            TrimStale();
        }
        else if (_stale.TryAdd(state.Id, (state.OpenAs ?? state.Name, false)))
        {
            _hadTurn.Remove(nameof(StaleToast));
            if (Current is StaleToast shown)
            {
                _stale[state.Id] = (state.OpenAs ?? state.Name, true);
                Show(MakeStale([.. shown.Ids, state.Id]), ToastChange.Refreshed);
            }
            else
            {
                Decide();
            }
        }
    }

    /// <summary>О каждом браузере один раз: человек сделать тут может немного, а запускает он его по десять раз на дню.</summary>
    public void Loses(ProtectedProgramState state)
    {
        if (!state.LosesLogins || !_toldLoses.Add(state.Id))
            return;
        _loses.Add(new(state.Id, state.Name));
        Decide();
    }

    /// <summary>Человек как раз ставит программу или переносит папку: сказать надо сразу, пока ошибка на экране.</summary>
    public void DecoyLeft(string name, string? by = null)
    {
        _decoys.RemoveAll(d => d.Name == name);
        _decoys.Add(new(name, by));
        Decide();
    }

    public void PlainStart(string id)
    {
        if (Current is PlainStartToast)
            return;
        _plainId = id;
        _plain = true;
        Decide();
    }

    private string _plainId = "";

    /// <summary>Повторы служба сводит в одну запись с растущим счётчиком, и о каждом говорим заново.</summary>
    public void Self(SelfEvent e, bool fresh)
    {
        var before = _seen.GetValueOrDefault(e.Id);
        _seen[e.Id] = e.Count;
        // О неверном PIN человек знает сам.
        var tell = e.IsAttack && e.Kind != SelfEventKind.WrongPin || e.Kind == SelfEventKind.Resumed;
        if (!fresh || !tell || e.Count <= before)
            return;
        if (e.Kind == SelfEventKind.Resumed)
        {
            _on = new(null);
            Decide();
            return;
        }

        // Впервые увиденная запись могла вырасти ещё до этого окна: о прежних попытках уже говорили.
        var attack = new Attack(e, before == 0 ? 1 : e.Count - before);
        _again.RemoveAll(a => a.Same(attack));
        _repeats.Remove(e.Id);
        var shown = Current switch { SelfToast s => s.Attacks, FailedToast f => f.Attacks, _ => null };
        // Одинаковыми просьбами нельзя закрыть от человека всё остальное: о них говорим не чаще раза в минуту.
        if (e.Kind == SelfEventKind.Forged && !_attacks.Concat(shown ?? []).Any(attack.Same))
        {
            if (Now - _forgedAt < ForgedAgain)
                return;
            _forgedAt = Now;
        }

        if (shown is null)
        {
            Add(_attacks, attack);
            _hadTurn.Remove(nameof(FailedToast));
            Decide();
            return;
        }

        var isNew = !shown.Any(attack.Same);
        var all = shown.ToList();
        Add(all, attack);
        Current = Current is FailedToast failed ? failed with { Attacks = all } : ((SelfToast)Current!) with { Attacks = all };
        if (isNew && _age < LongestSelf)
            (_left, _overGame) = (_total, TimeSpan.Zero);
        Changed?.Invoke(isNew ? ToastChange.Refreshed : ToastChange.Bumped);
    }

    private static void Add(List<Attack> list, Attack attack)
    {
        var at = list.FindIndex(attack.Same);
        if (at < 0)
            list.Add(attack);
        else
            list[at] = attack with { Count = list[at].Count + attack.Count };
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
            if (Current is FailedToast shown && shown.Ids.Contains(state.Id) && MakeFailed(shown.Ids, shown.Attacks) is var now && now.Problem != shown.Problem)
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
        {
            // Красное уступило место на время, и починилось, пока его не было видно.
            if (_failures.Count == 0 && _hadTurn.Remove(nameof(FailedToast)))
            {
                _on = new(state.Name);
                Decide();
            }

            return;
        }

        // Говорим о починке, только если человек видел, что было сломано. Пока чинится не всё, ждём.
        var broken = ids.Where(_failures.ContainsKey).ToArray();
        if (broken.Length > 0)
        {
            if (Current is FailedToast failed)
                Current = MakeFailed(broken, failed.Attacks);
            else if (Current is StillFailedToast)
                Current = new StillFailedToast(broken, Names(broken));
            else
                _still = new(broken, Names(broken));
            if (Current is FailedToast or StillFailedToast)
                Changed?.Invoke(ToastChange.Refreshed);
            return;
        }

        _still = null;
        var on = new GuardOnToast(ids.Count == 1 ? state.Name : null);
        if (Current is FailedToast { Attacks: { Count: > 0 } attacks })
        {
            // Осталась отбитая атака. Если завершали службу, карточка сама скажет, что охрана снова включена.
            if (attacks.All(a => a.Event.Kind != SelfEventKind.Killed))
                _on = on;
            Show(new SelfToast(attacks, _failures.Count > 0), ToastChange.Refreshed);
        }
        else if (Current is FailedToast or StillFailedToast)
        {
            Show(on, ToastChange.Refreshed);
        }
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
        _plugins.RemoveAll(p => !ids.Contains(p.Id));
        _loses.RemoveAll(p => !ids.Contains(p.Id));
        TrimStale();
        RefreshSelf();
        if (_still?.Ids.Intersect(gone).Any() == true)
            _still = null;
        if (Current is PluginToast p && !ids.Contains(p.Id) || Current is LosesToast l && !ids.Contains(l.Id))
            Hide();
        if ((Current switch { FailedToast f => f.Ids, StillFailedToast s => s.Ids, _ => [] }).Intersect(gone).Any())
        {
            // Если сломано что-то ещё, о нём и об атаках расскажем заново.
            PutBack();
            Hide();
        }
    }

    public void Update(string version)
    {
        _update = new(version);
        Decide();
    }

    // ---- Кого показать ----

    /// <summary>Кто ждёт своей очереди.</summary>
    private IEnumerable<Toast> Waiting(bool busy)
    {
        var due = _failures.Where(f => IsDue(f.Value)).ToArray();
        if (due.Any(f => !f.Value.Told))
            yield return MakeFailed([.. due.Select(f => f.Key)], [.. _attacks]);
        else if (_attacks.Count > 0)
            yield return new SelfToast([.. _attacks], _failures.Count > 0, _attacks.All(a => _repeats.Contains(a.Event.Id)));
        // До закрытия сейфа остались минуты, конца игры оно не ждёт.
        if (_soon is { } soon)
            yield return soon;
        if (busy)
            yield break;
        foreach (var safe in SafeWaiting())
            yield return safe;
        foreach (var decoy in _decoys)
            yield return new DecoyToast(decoy.Name, decoy.By);
        foreach (var plugin in _plugins)
            yield return plugin;
        if (_plain)
            yield return new PlainStartToast(_plainId);
        if (_stale.Values.Any(s => !s.Told))
            yield return MakeStale([.. _stale.Where(s => !s.Value.Told).Select(s => s.Key)]);
        foreach (var loses in _loses)
            yield return loses;
        if (_still is { } still)
            yield return still;
        if (_denied.Count > 0)
            yield return new DeniedToast([.. _denied], _away);
        if (_on is { } on)
            yield return on;
        if (_update is { } update)
            yield return update;
    }

    /// <summary>Уведомление ушло на экран, ждать ему больше нечего.</summary>
    private void Take(Toast toast)
    {
        switch (toast)
        {
            case FailedToast f:
                foreach (var id in f.Ids)
                    _failures[id].Told = true;
                _still = null;
                TakeAttacks();
                break;
            case SelfToast:
                TakeAttacks();
                break;
            case DecoyToast d:
                _shownDecoy = _decoys.First(x => x.Name == d.Name);
                _decoys.Remove(_shownDecoy);
                break;
            case PluginToast p:
                _plugins.RemoveAll(x => x.Id == p.Id);
                break;
            case PlainStartToast:
                _plain = false;
                break;
            case StaleToast s:
                foreach (var id in s.Ids)
                    _stale[id] = _stale[id] with { Told = true };
                break;
            case LosesToast l:
                _loses.RemoveAll(x => x.Id == l.Id);
                break;
            case StillFailedToast:
                _still = null;
                break;
            case DeniedToast:
                _denied.Clear();
                _away = false;
                break;
            case GuardOnToast:
                _on = null;
                break;
            case UpdateToast:
                _update = null;
                break;
            default:
                TakeSafe(toast);
                break;
        }
    }

    private void TakeAttacks()
    {
        foreach (var attack in _attacks)
            _repeats.Remove(attack.Event.Id);
        _attacks.Clear();
    }

    /// <summary>Уведомление вытеснили, а не прочитали: пусть ждёт дальше. Мелочи вроде «охрана снова включена» не возвращаем.</summary>
    private void PutBack()
    {
        switch (Current)
        {
            case FailedToast f:
                foreach (var id in f.Ids)
                    if (_failures.TryGetValue(id, out var failure))
                        failure.Told = false;
                _attacks.InsertRange(0, f.Attacks);
                break;
            case SelfToast s:
                _attacks.InsertRange(0, s.Attacks);
                break;
            case DecoyToast when _shownDecoy is { } decoy:
                _decoys.Insert(0, decoy);
                break;
            case PluginToast p:
                _plugins.Insert(0, p);
                break;
            case PlainStartToast:
                _plain = true;
                break;
            case StaleToast s:
                foreach (var id in s.Ids.Where(_stale.ContainsKey))
                    _stale[id] = _stale[id] with { Told = false };
                break;
            case LosesToast l:
                _loses.Insert(0, l);
                break;
            case DeniedToast d:
                _denied.InsertRange(0, d.Items);
                break;
            case UpdateToast u:
                _update = u;
                break;
            default:
                PutBackSafe();
                break;
        }
    }

    // Кто уже уступал место; null у тех, кто уходит сам.
    private static string? Key(Toast toast) => toast switch
    {
        PluginToast p => nameof(PluginToast) + p.Id,
        LosesToast l => nameof(LosesToast) + l.Id,
        FailedToast or PlainStartToast or StaleToast or SafeSoonToast or SafeLeftToast or SafeFailedToast => toast.GetType().Name,
        _ => null,
    };

    private bool HadTurn(Toast toast) => Key(toast) is { } key && _hadTurn.Contains(key);

    /// <summary>Единственное место, где одно уведомление сменяет другое.</summary>
    private void Decide()
    {
        var waiting = Waiting(isBusy()).ToArray();
        if (Current is null)
        {
            if (waiting.OrderBy(HadTurn).ThenBy(Level).FirstOrDefault() is { } next)
                Put(next);
            return;
        }

        var level = Level(Current);
        if (waiting.Where(t => !HadTurn(t) && Level(t) < level).OrderBy(Level).FirstOrDefault() is { } better)
        {
            // Под курсором карточку не меняем: щелчок попал бы в чужую кнопку.
            if (_held && (Level(better) > 2 || _heldFor < LongestHold))
                return;
            PutBack();
            // Атаки из вытесненной карточки переезжают в красную, поэтому список собираем заново.
            Put(Waiting(isBusy()).First(t => Level(t) == Level(better)));
            return;
        }

        if (_held || _total > TimeSpan.Zero || _age < Turn)
            return;
        // Висеть это может часами, поэтому каждому ждущему даём показаться один раз.
        if (waiting.Where(t => !HadTurn(t) && Gets(t)).OrderBy(Level).FirstOrDefault() is { } lower)
        {
            PutBack();
            _hadTurn.Add(Key(Current)!);
            Put(lower);
        }
        else if (waiting.Where(t => Level(t) < level).OrderBy(Level).FirstOrDefault() is { } back)
        {
            PutBack();
            _hadTurn.Add(Key(Current)!);
            Put(back);
        }

        bool Gets(Toast t) => Level(t) >= level && (t is DeniedToast ? _age >= DeniedTurn : true) && (Current is not FailedToast || Level(t) <= 5);
    }

    private void Put(Toast toast)
    {
        Take(toast);
        Show(toast, HadTurn(toast) ? ToastChange.Returned : ToastChange.Shown);
    }

    // Пока красное на экране, новый сбой и отложенные атаки дописываются в него.
    private void Absorb()
    {
        if (Current is not FailedToast shown || Waiting(busy: true).FirstOrDefault(t => t is FailedToast or SelfToast) is not { } more)
            return;
        var attacks = shown.Attacks.ToList();
        foreach (var attack in _attacks)
            Add(attacks, attack);
        Take(more);
        Current = MakeFailed([.. _failures.Where(f => IsDue(f.Value)).Select(f => f.Key)], attacks);
        Changed?.Invoke(ToastChange.Refreshed);
    }

    /// <param name="held">На уведомлении мышь или его тянут: время стоит.</param>
    public void Tick(TimeSpan step, bool held)
    {
        // После сна компьютера прошёл час, а человек видел уведомление секунду.
        step = step > LongestStep ? LongestStep : step;
        _now += step;
        foreach (var failure in _failures.Values)
            failure.Age += step;
        foreach (var decoy in _decoys)
            decoy.Age += step;
        _decoys.RemoveAll(d => d.Age > DecoyLives);
        _held = held && Current is not null;
        _heldFor = _held ? _heldFor + step : TimeSpan.Zero;

        var busy = isBusy();
        if (!busy)
        {
            AfterGame();
        }
        else if (Current is not (null or SelfToast or FailedToast or SafeSoonToast))
        {
            // Началась игра: недочитанное расскажем после неё.
            _away |= Current is DeniedToast;
            PutBack();
            Hide();
        }

        Absorb();
        if (Current is null)
        {
            _rest -= step;
            if (_rest <= TimeSpan.Zero)
                Decide();
            return;
        }

        var shown = Current;
        Decide();
        if (held || !ReferenceEquals(shown, Current))
            return;
        if (busy && (_overGame += step) >= OverGame)
        {
            Postpone();
            return;
        }

        _age += step;
        if (_total == TimeSpan.Zero)
            return;
        _left -= step;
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
        if (Key(Current) is { } key)
            _hadTurn.Remove(key);
        Current = null;
        _held = false;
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
        return new(left, [.. left.Select(id => _stale[id].Name).Distinct()]);
    }

    private static bool IsDue(Failure f) => f.Age >= RepairTime;

    private string[] Names(IEnumerable<string> ids) => [.. ids.Select(id => _failures[id].State.Name)];

    private FailedToast MakeFailed(IReadOnlyList<string> ids, IReadOnlyList<Attack> attacks)
    {
        var problems = ids.Select(id => _failures[id].State.Problem).Distinct().ToArray();
        return new(ids, Names(ids), problems is [GuardProblem.NoData or GuardProblem.NoDriver] ? problems[0] : null) { Attacks = attacks };
    }

    // Поверх игры важное висит недолго и освобождает угол экрана. Убранное руками не повторяем: его видели.
    private void Postpone()
    {
        _again.AddRange(Current switch { SelfToast s => s.Attacks, FailedToast f => f.Attacks, _ => [] });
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
        foreach (var attack in _again)
        {
            _repeats.Add(attack.Event.Id);
            Add(_attacks, attack);
        }

        _again.Clear();
        foreach (var failure in _failures.Values.Where(f => f.Again))
            failure.Again = failure.Told = false;
    }

    private void Show(Toast toast, ToastChange change)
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
