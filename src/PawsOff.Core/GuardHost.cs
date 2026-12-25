namespace PawsOff.Core;

/// <summary>
/// Связывает охрану, сведение отказов и журнал. Им пользуются служба и демонстрационный режим
/// приложения. Новое событие публикуется сразу, повторные отказы копятся и уходят пачкой,
/// чтобы тысяча открытых файлов не превратилась в тысячу строк журнала и сообщений.
/// </summary>
public sealed class GuardHost : IDisposable
{
    public const int HistoryLimit = 500;

    private readonly IGuard _guard;
    private readonly Journal _journal;
    private readonly DenialAggregator _aggregator = new();
    private readonly Dictionary<Guid, DenialEvent> _events = [];
    private readonly HashSet<Guid> _dirty = [];
    private readonly HashSet<Guid> _busy = [];
    private readonly Lock _gate = new();
    private readonly TimeSpan _flushEvery;
    private ITimer? _timer;
    private readonly TimeProvider _time;

    /// <summary>
    /// Вызывается под внутренней блокировкой, чтобы старый снимок не обогнал новый: обработчик
    /// не должен ждать, только поставить в очередь.
    /// </summary>
    public event Action<DenialEvent>? EventChanged;
    public event Action<ProtectedProgramState>? ProgramChanged;

    /// <summary>Журнал не записался (диск полон и т.п.). Охрана при этом продолжает работать.</summary>
    public event Action<Exception>? Faulted;

    public event Action<bool>? PausedChanged;

    public GuardHost(IGuard guard, Journal journal, TimeProvider? time = null, TimeSpan? flushEvery = null, IAccess? access = null, SelfJournal? self = null)
    {
        Access = access;
        Self = self;
        _guard = guard;
        _journal = journal;
        _time = time ?? TimeProvider.System;
        _flushEvery = flushEvery ?? TimeSpan.FromMilliseconds(500);
    }

    public IReadOnlyList<ProtectedProgramState> Programs => _guard.Programs;
    public GuardSettings Settings => _guard.Settings;

    public DecoyInfo Decoys => _guard.Decoys;
    public event Action<DecoyInfo>? DecoysChanged
    {
        add => _guard.DecoysChanged += value;
        remove => _guard.DecoysChanged -= value;
    }

    /// <summary>Поставить приманки можно и без PIN.</summary>
    public GuardActionResult SetDecoys(bool on) => on ? _guard.SetDecoys(true) : WithConsent(PinAction.Decoys, () => _guard.SetDecoys(false));

    /// <summary>Без него выключить охрану нельзя совсем.</summary>
    public IAccess? Access { get; }

    /// <summary>Список программ и выбор человека; null, если искать программы некому.</summary>
    public ProgramRegistry? Registry { get; init; }

    /// <summary>Перестать сторожить программы. PIN человек уже ввёл, его проверил страж.</summary>
    public GuardActionResult Skip(string user, IReadOnlyList<string> ids) =>
        Registry is null ? Failed : WithConsent(PinAction.Skip(ids), () => Registry.Skip(user, ids));

    /// <summary>Признать плагины своими. Плагин видит всё, что видит программа, поэтому нужен PIN.</summary>
    public GuardActionResult Trust(string id, IReadOnlyList<string> hashes) => WithConsent(PinAction.Trust(id, hashes), () => _guard.Trust(id, hashes));

    /// <summary>Стереть данные старой программы. Вернуть их нельзя, поэтому нужен PIN.</summary>
    public GuardActionResult Clear(string id) => WithConsent(PinAction.Clear(id), () => _guard.Clear(id));

    private static readonly GuardActionResult Failed = new(false, GuardProblem.Unknown);

    private GuardActionResult WithConsent(PinAction action, Func<GuardActionResult> act)
    {
        if (Access?.IsAllowed(action) != true)
            return new(false, GuardProblem.StalePin);
        var result = act();
        // Стража тут нет (демонстрация, консоль): согласие тратим сами, как это сделал бы он.
        (Access as AccessGate)?.Spend(action);
        return result;
    }

    /// <summary>Журнал о самом стороже.</summary>
    public SelfJournal? Self { get; }

    /// <summary>Наше ли это окно: диалог «Сохранить» в нём заглядывает в чужие папки, отказы ему в журнал не нужны.</summary>
    public Func<int, bool>? IsOwnWindow { get; set; }

    /// <summary>Выключить охрану до перезагрузки или до следующего запуска программы.</summary>
    public GuardActionResult Pause()
    {
        // Страж мог и отказать: тогда охрана работает, и говорить «выключена» нельзя.
        var result = WithConsent(PinAction.Pause, () => _guard.SetPaused(true) ? GuardActionResult.Ok : Failed);
        if (!result.Success)
            return result;
        Self?.Add(SelfEventKind.Paused);
        PausedChanged?.Invoke(true);
        return result;
    }

    /// <summary>Включить охрану может кто угодно, PIN для этого не нужен.</summary>
    public void Resume()
    {
        _guard.SetPaused(false);
        Self?.Add(SelfEventKind.Resumed);
        PausedChanged?.Invoke(false);
    }

    public void Start()
    {
        lock (_gate)
        {
            // Процессы из прошлого запуска службы уже не наши: решать по ним нечего.
            foreach (var old in _journal.Read(HistoryLimit))
                _events[old.Id] = old with { Frozen = false, ProcessGone = true };
        }

        Self?.CloseOldPause();
        if (Access is not null && Self is not null)
            Access.Happened += Self.Add;
        _guard.Denied += OnDenied;
        _guard.ProcessExited += OnExited;
        _guard.ProgramChanged += OnProgramChanged;
        _timer = _time.CreateTimer(_ => Flush(), null, _flushEvery, _flushEvery);
        _guard.Start();
    }

    public IReadOnlyList<DenialEvent> Events()
    {
        lock (_gate)
            return _events.Values.OrderBy(e => e.Time).TakeLast(HistoryLimit).ToArray();
    }

    /// <summary>Отдать все события так, чтобы между ними не вклинилось изменение.</summary>
    public void VisitEvents(Action<IReadOnlyList<DenialEvent>> visit)
    {
        lock (_gate)
            visit(Events());
    }

    public void Flush()
    {
        Self?.Flush();
        lock (_gate)
        {
            var changed = _dirty.Where(_events.ContainsKey).Select(id => _events[id]).ToArray();
            _dirty.Clear();
            foreach (var e in changed)
            {
                Write(e);
                EventChanged?.Invoke(e);
            }
        }
    }

    public async Task<GuardActionResult> DecideAsync(Guid eventId, UserDecision decision, CancellationToken ct = default)
    {
        if (decision == UserDecision.None || !Enum.IsDefined(decision))
            return new(false, "Неизвестное решение.");

        ProcessKey key;
        lock (_gate)
        {
            if (!_events.TryGetValue(eventId, out var current))
                return new(false, "Событие не найдено.");
            if (!current.CanDecide)
                return new(false, "По этому событию решение уже не нужно.");
            if (!_busy.Add(eventId))
                return new(false, "Решение уже выполняется.");
            key = current.Process.Key;
        }

        try
        {
            var result = await _guard.ApplyAsync(key, decision, ct).ConfigureAwait(false);
            if (!result.Success)
                return result;

            lock (_gate)
            {
                var updated = _events[eventId] with
                {
                    Decision = decision,
                    Frozen = decision == UserDecision.KeepFrozen,
                };
                _events[eventId] = updated;
                _aggregator.Replace(updated);
                _dirty.Remove(eventId);
                Write(updated);
                EventChanged?.Invoke(updated);
            }

            return result;
        }
        finally
        {
            lock (_gate)
                _busy.Remove(eventId);
        }
    }

    private void OnDenied(DenialAttempt attempt)
    {
        if (!attempt.Frozen && IsOwnWindow?.Invoke(attempt.Process.Pid) == true)
            return;
        lock (_gate)
        {
            var (entry, isNew) = _aggregator.Add(attempt);
            _events[entry.Id] = entry;
            if (isNew)
            {
                Write(entry);
                Trim();
                EventChanged?.Invoke(entry);
            }
            else
            {
                _dirty.Add(entry.Id);
            }
        }
    }

    private void OnExited(ProcessKey key)
    {
        lock (_gate)
        {
            _aggregator.Remove(key);
            // У процесса бывает два события: сначала ему отказали, потом он взялся за саму охрану.
            foreach (var current in _events.Values.Where(e => e.Process.Key == key && !e.ProcessGone).ToArray())
            {
                var updated = current with { ProcessGone = true };
                _events[updated.Id] = updated;
                _dirty.Remove(updated.Id);
                Write(updated);
                EventChanged?.Invoke(updated);
            }
        }
    }

    private void OnProgramChanged(ProtectedProgramState state) => ProgramChanged?.Invoke(state);

    // Ждущие решения события не выбрасываются, сколько бы их ни набралось.
    private void Trim()
    {
        if (_events.Count <= HistoryLimit)
            return;
        foreach (var old in _events.Values.Where(e => !e.CanDecide).OrderBy(e => e.LastTime)
                     .Take(_events.Count - HistoryLimit).ToArray())
        {
            _events.Remove(old.Id);
            _dirty.Remove(old.Id);
            if (_aggregator.Find(old.Process.Key)?.Id == old.Id)
                _aggregator.Remove(old.Process.Key);
        }
    }

    private void Write(DenialEvent entry)
    {
        try
        {
            _journal.Append(entry);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Faulted?.Invoke(ex);
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        if (Access is not null && Self is not null)
            Access.Happened -= Self.Add;
        _guard.Denied -= OnDenied;
        _guard.ProcessExited -= OnExited;
        _guard.ProgramChanged -= OnProgramChanged;
        Flush();
        _guard.Dispose();
    }
}
