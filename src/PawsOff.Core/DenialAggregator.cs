namespace PawsOff.Core;

/// <summary>
/// Сводит поток отказов в события: один процесс (номер и время запуска) даёт одно событие.
/// Потокобезопасность обеспечивает вызывающий (см. <see cref="GuardHost"/>).
/// </summary>
public sealed class DenialAggregator
{
    /// <summary>Потолки нужны, чтобы событие помещалось в одно сообщение канала.</summary>
    public const int MaxFiles = 100;
    public const int MaxText = 1024;
    public const int MaxList = 32;

    private readonly Dictionary<ProcessKey, State> _states = [];

    private sealed class State
    {
        public required DenialEvent Event;
        public readonly HashSet<string> Seen = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <returns>Свежий снимок события и признак, что оно только что появилось.</returns>
    public (DenialEvent Event, bool IsNew) Add(DenialAttempt attempt)
    {
        var key = attempt.Process.Key;
        var file = Clip(attempt.FilePath);
        var program = Clip(attempt.ProgramId);
        // Завершил охрану: новый случай, даже если раньше этот процесс уже отпустили.
        if (!_states.TryGetValue(key, out var state) || attempt.Reason is DenialReason.KilledGuard or DenialReason.TookPipe && state.Event is not { AgainstGuard: true, CanDecide: true })
        {
            state = new State
            {
                Event = new DenialEvent
                {
                    Id = Guid.NewGuid(),
                    Time = attempt.Time,
                    LastTime = attempt.Time,
                    Process = Clip(attempt.Process),
                    ProgramIds = [program],
                    Files = [file],
                    Attempts = 1,
                    Ancestry = attempt.Ancestry.Take(MaxList).Select(Clip).ToArray(),
                    FirstSeen = attempt.FirstSeen,
                    Connections = attempt.Connections.Take(MaxList).Select(Clip).ToArray(),
                    Frozen = attempt.Frozen,
                    Reason = attempt.Reason,
                    Detail = attempt.Detail is null ? null : Clip(attempt.Detail),
                },
            };
            state.Seen.Add(file);
            _states[key] = state;
            return (state.Event, true);
        }

        var old = state.Event;
        var files = old.Files;
        if (files.Count < MaxFiles && state.Seen.Add(file))
            files = [.. files, file];

        state.Event = old with
        {
            LastTime = attempt.Time > old.LastTime ? attempt.Time : old.LastTime,
            Attempts = old.Attempts + 1,
            Files = files,
            ProgramIds = old.ProgramIds.Contains(program) || old.ProgramIds.Count >= MaxList
                ? old.ProgramIds
                : [.. old.ProgramIds, program],
            Connections = old.Connections.Union(attempt.Connections.Select(Clip)).Take(MaxList).ToArray(),
            Frozen = old.Frozen || (attempt.Frozen && old.Decision != UserDecision.ReleaseWithoutAccess),
        };
        return (state.Event, false);
    }

    /// <summary>Записать изменённое событие обратно (решение, завершение процесса).</summary>
    public void Replace(DenialEvent updated)
    {
        if (_states.TryGetValue(updated.Process.Key, out var state))
            state.Event = updated;
    }

    public DenialEvent? Find(ProcessKey key) => _states.TryGetValue(key, out var s) ? s.Event : null;

    public void Remove(ProcessKey key) => _states.Remove(key);

    private static string Clip(string text) => text.Length <= MaxText ? text : text[..MaxText];

    private static ProcessInfo Clip(ProcessInfo p) => p with
    {
        ImagePath = Clip(p.ImagePath),
        Publisher = p.Publisher is null ? null : Clip(p.Publisher),
    };
}
