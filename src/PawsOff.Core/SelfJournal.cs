namespace PawsOff.Core;

/// <summary>Что случилось с самим сторожем. Имена лежат в журнале, не переименовывать.</summary>
public enum SelfEventKind
{
    // Forged: служба просила снять охрану, а PIN на это никто не вводил.
    WrongPin, PinLocked, WrongKey, Forged, Killed, WindowKilled,
    Paused, Resumed, PinSet, PinChanged, KeyChanged, Emergency, Crashed, WindowCrashed, HelloOn, HelloOff, NewCode,
}

/// <summary>Кто завершил службу или окно: программа, чем она запущена и от чьего имени.</summary>
public sealed record Culprit(string Path, string? Parent, string? User);

public sealed record SelfEvent : IJournalEntry
{
    public required Guid Id { get; init; }
    public required DateTimeOffset Time { get; init; }
    public required DateTimeOffset LastTime { get; init; }
    public required SelfEventKind Kind { get; init; }
    public int Count { get; init; } = 1;
    /// <summary>null, если виновник неизвестен или его в этом случае нет.</summary>
    public Culprit? By { get; init; }

    /// <summary>Похоже на попытку убрать сторожа, а не на обычное действие хозяина.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsAttack => Kind <= SelfEventKind.WindowKilled;

    internal bool Merges => IsAttack || Kind is SelfEventKind.Crashed or SelfEventKind.WindowCrashed;
}

/// <summary>
/// Журнал о самом стороже. Одинаковые попытки подряд сводятся в одну запись, а их счётчик уходит на
/// диск вместе с <see cref="Flush"/>: окно можно убивать по кругу.
/// </summary>
public sealed class SelfJournal(JournalFile<SelfEvent> file, TimeProvider? time = null)
{
    public const int Limit = 200;
    public static readonly TimeSpan MergeWithin = TimeSpan.FromMinutes(10);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly HashSet<Guid> _dirty = [];
    private List<SelfEvent>? _events;

    /// <summary>Вызывается под блокировкой: обработчик не должен ждать.</summary>
    public event Action<SelfEvent>? Changed;
    public event Action<Exception>? Faulted;

    private List<SelfEvent> Events => _events ??= [.. file.Read(Limit)];

    public void Add(SelfEventKind kind) => Add(kind, null);

    public void Add(SelfEventKind kind, Culprit? by)
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            var index = Events.FindLastIndex(e => e.Kind == kind && e.By == by);
            if (index >= 0 && Events[index] is { Merges: true } last && now - last.LastTime < MergeWithin && now >= last.LastTime)
            {
                Events[index] = last with { LastTime = now, Count = last.Count + 1 };
                _dirty.Add(last.Id);
                return;
            }

            var added = new SelfEvent { Id = Guid.NewGuid(), Time = now, LastTime = now, Kind = kind, By = by };
            Events.Add(added);
            if (Events.Count > Limit)
                Events.RemoveAt(0);
            Publish(added);
        }
    }

    public void Flush()
    {
        lock (_gate)
        {
            if (_dirty.Count == 0)
                return;
            foreach (var e in Events.Where(e => _dirty.Contains(e.Id)).ToArray())
                Publish(e);
            _dirty.Clear();
        }
    }

    public void Visit(Action<IReadOnlyList<SelfEvent>> visit)
    {
        lock (_gate)
            visit(Events);
    }

    /// <summary>Выключение по PIN живёт до перезапуска службы, поэтому при старте закрываем его записью.</summary>
    public void CloseOldPause()
    {
        lock (_gate)
        {
            if (Events.FindLast(e => e.Kind is SelfEventKind.Paused or SelfEventKind.Resumed) is { Kind: SelfEventKind.Paused })
                Add(SelfEventKind.Resumed);
        }
    }

    private void Publish(SelfEvent e)
    {
        try
        {
            file.Append(e);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Faulted?.Invoke(ex);
        }

        Changed?.Invoke(e);
    }
}
