using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;
using PawsOff.Core;

namespace PawsOff.Protection;

/// <summary>
/// Отказы по процессам: один процесс, один случай. Заморозка идёт прямо внутри запроса чужого
/// процесса: пока не вернёмся, он ждёт ответа и об отказе не знает.
/// </summary>
internal sealed class Incidents : IDisposable
{
    private readonly GuardSettings _settings;
    private readonly FirstSeen _firstSeen;
    private readonly string _quarantine;
    private readonly ConcurrentDictionary<ProcessKey, Incident> _all = [];
    // Переполнится только при тысячах отказов в секунду: тогда теряем счёт попыток, не сами отказы.
    private readonly Channel<Action> _queue = Channel.CreateBounded<Action>(
        new BoundedChannelOptions(10_000) { FullMode = BoundedChannelFullMode.DropWrite });

    public event Action<DenialAttempt>? Denied;
    public event Action<ProcessKey>? Exited;

    private sealed class Incident(ProcessKey key, SafeProcessHandle? process)
    {
        public readonly ProcessKey Key = key;
        // Пока описатель открыт, номер процесса не достанется другому.
        public readonly SafeProcessHandle? Process = process;
        public ProcessInfo? Info;
        public IReadOnlyList<ProcessInfo> Ancestry = [];
        public IReadOnlyList<string> Connections = [];
        public DateTimeOffset FirstSeen;
        public List<(int Pid, SafeProcessHandle Handle)> Frozen = [];
        public bool Silent, Closed;
        public RegisteredWaitHandle? Wait;
    }

    public Incidents(GuardSettings settings, FirstSeen firstSeen, string quarantine)
    {
        _settings = settings;
        _firstSeen = firstSeen;
        _quarantine = quarantine;
        _ = Task.Run(async () =>
        {
            await foreach (var action in _queue.Reader.ReadAllAsync())
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    Trace.TraceError(ex.ToString());
                }
            }
        });
    }

    public void Report(int pid, Rejection rejection, string programId, string file)
    {
        var incident = Get(pid);
        DenialAttempt attempt;
        lock (incident)
        {
            if (incident.Closed)
                return;
            if (incident.Info is null)
                Examine(incident, rejection);
            if (incident.Silent)
                return;
            attempt = new DenialAttempt(DateTimeOffset.Now, incident.Info!, programId, file, incident.FirstSeen,
                incident.Ancestry, incident.Frozen.Count > 0, incident.Connections)
            {
                Reason = rejection.Reason,
                Detail = rejection.Detail,
            };
        }

        _queue.Writer.TryWrite(() => Denied?.Invoke(attempt));
    }

    /// <summary>Служба говорит, что этот процесс завершил охрану. Верим ей только в этом: подпись смотрим сами.</summary>
    /// <returns>Заморожен ли он.</returns>
    public bool Accuse(ProcessKey key, string guardPath)
    {
        using (var process = Processes.Open(key.Pid, Native.ProcessQueryLimited))
        {
            if (process.IsInvalid || Processes.StartTime(process) is not { } start || DateTimeOffset.FromFileTime(start) != key.StartTime)
                return false;
        }

        var incident = Get(key.Pid);
        lock (incident)
        {
            if (incident.Closed || incident.Key != key)
                return false;
            if (incident.Info is null)
                Examine(incident, new Rejection(DenialReason.KilledGuard));
            else if (incident.Frozen.Count == 0 && incident.Info.Publisher is null && _settings.FreezeUnsignedPrograms)
                incident.Frozen = Freeze(key.Pid);
            if (incident.Frozen.Count == 0)
                return false;
            var attempt = new DenialAttempt(DateTimeOffset.Now, incident.Info!, DenialAttempt.GuardItself, guardPath, incident.FirstSeen,
                incident.Ancestry, true, incident.Connections) { Reason = DenialReason.KilledGuard };
            return _queue.Writer.TryWrite(() => Denied?.Invoke(attempt));
        }
    }

    private Incident Get(int pid)
    {
        const int query = Native.ProcessQueryLimited | Native.ProcessSynchronize;
        // Полное право на сведения нужно карантину: без него не сверить файл с образом процесса.
        var process = Processes.Open(pid, query | Native.ProcessQuery | Native.ProcessSuspendResume | Native.ProcessTerminate);
        if (process.IsInvalid)
        {
            process.Dispose();
            process = Processes.Open(pid, query);
        }

        var start = process.IsInvalid ? null : Processes.StartTime(process);
        var key = new ProcessKey(pid, start is { } time ? DateTimeOffset.FromFileTime(time) : DateTimeOffset.UnixEpoch);
        var fresh = new Incident(key, start is null ? null : process);
        var incident = _all.GetOrAdd(key, fresh);
        if (incident != fresh || start is null)
            process.Dispose();
        return incident;
    }

    private void Examine(Incident incident, Rejection rejection)
    {
        var pid = incident.Key.Pid;
        var path = incident.Process is { } process ? Processes.ImagePath(process) : null;
        var publisher = path is null ? null : Signatures.Publisher(path);
        var suspicious = path is not null && publisher is null && Processes.UserWritable(path, pid);

        // Морозим новое и подозрительное: без подписи и из места, куда пишет пользователь. Остальным
        // хватает отказа. Свою программу с непрошедшей проверкой не морозим: сбой запер бы её саму.
        // shortcut: возраст программы и её хеш ещё не учитываем.
        // Завершившему охрану хватит и отсутствия подписи: с правами администратора он мог лечь куда угодно.
        if (_settings.FreezeUnsignedPrograms && (suspicious && rejection.Reason == DenialReason.OtherProgram
            || publisher is null && rejection.Reason == DenialReason.KilledGuard))
            incident.Frozen = Freeze(pid);

        incident.Info = new ProcessInfo(pid, incident.Key.StartTime, path ?? "?", publisher);
        // Имени мало: вор назовётся explorer.exe. Молчим только о подписанном Microsoft.
        incident.Silent = path is not null && publisher is "Microsoft Corporation" or "Microsoft Windows"
            && _settings.SilentDeny.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);
        if (!incident.Silent)
        {
            incident.Ancestry = Processes.Ancestry(pid);
            incident.Connections = Processes.Connections(pid);
            incident.FirstSeen = path is null ? DateTimeOffset.Now : _firstSeen.Note(path);
        }

        if (incident.Process is not null)
        {
            var handle = new ManualResetEvent(false) { SafeWaitHandle = new SafeWaitHandle(incident.Process.DangerousGetHandle(), false) };
            incident.Wait = ThreadPool.RegisterWaitForSingleObject(handle, (_, _) => Background.Run(() => Close(incident), m => Trace.TraceError(m)), null, -1, true);
        }
    }

    private void Close(Incident incident)
    {
        lock (incident)
        {
            if (incident.Closed)
                return;
            incident.Closed = true;
            incident.Wait?.Unregister(null);
            foreach (var (_, handle) in incident.Frozen)
            {
                // Замороженный сам не выйдет: его завершили. Управлять его потомками больше нечем, а отпускать их нельзя.
                Native.TerminateProcess(handle, 1);
                handle.Dispose();
            }

            incident.Process?.Dispose();
        }

        _all.TryRemove(incident.Key, out _);
        if (!incident.Silent)
            _queue.Writer.TryWrite(() => Exited?.Invoke(incident.Key));
    }

    public GuardActionResult Apply(ProcessKey key, UserDecision decision)
    {
        if (decision == UserDecision.KeepFrozen)
            return GuardActionResult.Ok;
        if (!_all.TryGetValue(key, out var incident))
        {
            return decision == UserDecision.Quarantine
                ? new(false, "Программа уже завершилась, её файл остался на месте.")
                : GuardActionResult.Ok;
        }

        lock (incident)
        {
            if (incident.Closed || incident.Frozen.Count == 0)
                return new(false, "Программа уже не заморожена.");
            if (decision == UserDecision.ReleaseWithoutAccess)
            {
                // Дальше только отказы: замораживаем процесс лишь при первой встрече.
                foreach (var (_, handle) in incident.Frozen)
                {
                    Native.NtResumeProcess(handle);
                    handle.Dispose();
                }

                incident.Frozen = [];
                return GuardActionResult.Ok;
            }

            return Quarantine.Take(incident.Process!, incident.Info!, [.. incident.Frozen.Select(f => f.Handle)], _quarantine);
        }
    }

    // Процесс вместе с потомками. Повторяем, пока список растёт: потомок мог родиться во время обхода.
    internal static List<(int, SafeProcessHandle)> Freeze(int root)
    {
        var frozen = new List<(int Pid, SafeProcessHandle Handle)>();
        for (var round = 0; round < 5; round++)
        {
            var parents = Processes.Parents();
            var tree = new List<int> { root };
            for (var i = 0; i < tree.Count; i++)
            {
                foreach (var (child, parent) in parents)
                {
                    if (parent == tree[i] && !tree.Contains(child) && Processes.StartedAfter(child, tree[i]))
                        tree.Add(child);
                }
            }

            var added = false;
            foreach (var pid in tree.Where(p => frozen.All(f => f.Pid != p)))
            {
                var handle = Processes.Open(pid, Native.ProcessSuspendResume | Native.ProcessTerminate | Native.ProcessQueryLimited);
                if (!handle.IsInvalid && Native.NtSuspendProcess(handle) == 0)
                {
                    frozen.Add((pid, handle));
                    added = true;
                    continue;
                }

                handle.Dispose();
                if (pid == root)
                    return frozen;
            }

            if (!added)
                break;
        }

        return frozen;
    }

    // shortcut: после перезапуска службы замороженные остаются замороженными, но из окна их уже не
    // отпустить, только завершить в диспетчере задач. Исправить: хранить список и подхватывать его.
    public void Dispose() => _queue.Writer.TryComplete();
}
