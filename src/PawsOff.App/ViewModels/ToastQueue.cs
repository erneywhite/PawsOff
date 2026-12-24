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
public sealed record SelfToast(SelfEvent Event, bool Broken = false) : Toast;

/// <param name="Problem">null, если причины у программ разные или своих слов для неё нет.</param>
public sealed record FailedToast(IReadOnlyList<string> Ids, IReadOnlyList<string> Names, string? Problem) : Toast;

/// <summary>Окно об ошибке убрали, а охраны всё ещё нет.</summary>
public sealed record StillFailedToast(IReadOnlyList<string> Ids, IReadOnlyList<string> Names) : Toast;

public enum ToastChange { Shown, Bumped, Refreshed, Hidden }

/// <summary>
/// Что, когда и сколько показывать. Уведомление всегда одно: повтор той же программы прибавляет счётчик,
/// другая добавляет строку. Время идёт только в <see cref="Tick"/>, поэтому всё проверяется без окна.
/// </summary>
/// <param name="isBusy">Экран занят игрой или показом: молчим, потом расскажем одним уведомлением.</param>
public sealed class ToastQueue(Func<bool> isBusy)
{
    public static readonly TimeSpan RepairTime = TimeSpan.FromSeconds(15), LongestDenied = TimeSpan.FromSeconds(24);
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
    }

    private readonly Dictionary<string, Failure> _failures = [];
    private readonly Dictionary<Guid, int> _seen = [];
    private readonly List<DeniedItem> _waiting = [];
    private readonly Queue<SelfEvent> _self = new();
    private StillFailedToast? _still;
    private bool _resumed;
    private TimeSpan _left, _total, _age, _rest;

    public Toast? Current { get; private set; }

    /// <summary>Доля оставшегося времени; null, если уведомление само не уйдёт.</summary>
    public double? Left => _total == TimeSpan.Zero ? null : Math.Clamp(_left / _total, 0, 1);

    /// <summary>Охраны нет дольше, чем нужно на починку: значок у часов красный.</summary>
    public bool IsDown => _failures.Values.Any(IsDue);

    public bool NeedsTick => Current is not null || HasNext || _failures.Values.Any(f => !f.Told);

    /// <summary>Сообщать об обычных отказах.</summary>
    public bool TellDenied { get; set; } = true;

    public IReadOnlyList<MutedProgram> Muted { get; set; } = [];

    public event Action<ToastChange>? Changed;
    public event Action<IReadOnlyList<MutedProgram>>? MutedChanged;

    private bool HasNext => _still is not null || _self.Count > 0 || _resumed || _waiting.Count > 0;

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
        if (!fresh || e.Frozen || count <= 0 || !TellDenied || Muted.Any(m => m.Same(program)))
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
        else if (Current is not (FailedToast or StillFailedToast))
            Show(new DeniedToast([item], false));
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
            _resumed = true;
        else
            _self.Enqueue(e);
        if (isBusy() || Current is SelfToast || e.Kind == SelfEventKind.Resumed && Current is not null)
            return;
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

        if (isBusy())
        {
            if (Current is not null)
                PutBack();
            return;
        }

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
            if (_rest <= TimeSpan.Zero)
                Next();
            return;
        }

        if (held || _total == TimeSpan.Zero)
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
        switch (Current)
        {
            case DeniedToast denied:
                _waiting.InsertRange(0, denied.Items);
                break;
            case SelfToast self:
                _self.Enqueue(self.Event);
                break;
            case FailedToast failed:
                Forget(failed);
                break;
        }

        Hide();
    }

    private void Next()
    {
        if (_self.TryDequeue(out var self))
            Show(new SelfToast(self, _failures.Count > 0));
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

    private void Show(Toast toast, ToastChange change = ToastChange.Shown)
    {
        Current = toast;
        _left = _total = TimeSpan.FromSeconds(toast switch
        {
            DeniedToast => 10,
            MutedToast or StillFailedToast => 8,
            GuardOnToast => 6,
            SelfToast => 15,
            _ => 0,
        });
        _age = TimeSpan.Zero;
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
