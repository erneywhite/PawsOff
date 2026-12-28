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
    private readonly QuarantineStore _quarantine;
    private readonly ConcurrentDictionary<ProcessKey, Incident> _all = [];
    // Переполнится только при тысячах отказов в секунду: тогда теряем счёт попыток, не сами отказы.
    private readonly Channel<Action> _queue = Channel.CreateBounded<Action>(
        new BoundedChannelOptions(10_000) { FullMode = BoundedChannelFullMode.DropWrite });

    private readonly IReadOnlyList<string> _ours;
    private readonly FrozenList _saved;
    private readonly Action<string> _log;

    // Столько запрос чужого ждёт, пока мы его разглядываем. Файл чужой, и читаться он может сколько угодно.
    private static readonly TimeSpan StudyInRequest = TimeSpan.FromSeconds(2), AccuseLimit = TimeSpan.FromSeconds(20);
    // Вместе меньше, чем ждёт Accuse.
    private readonly TimeSpan _signatureLimit;
    private static readonly TimeSpan RightsLimit = TimeSpan.FromSeconds(3), DetailsLimit = TimeSpan.FromSeconds(2);
    private volatile bool _stopped;
    private const int MostWaiting = 1000;

    /// <summary>Имя программы под охраной, путь и издатель того, кто просил: промолчать ли об отказе.</summary>
    public Func<string, string, string?, bool>? IsQuiet { get; init; }

    public event Action<DenialAttempt>? Denied;
    public event Action<ProcessKey>? Exited;

    private sealed class Incident(ProcessKey key, SafeProcessHandle? process)
    {
        public readonly ProcessKey Key = key;
        // Пока описатель открыт, номер процесса не достанется другому.
        public readonly SafeProcessHandle? Process = process;
        public string? Path;
        /// <summary>null, пока разглядываем.</summary>
        public ProcessInfo? Info;
        public Task? Study;
        public (DenialReason Reason, string? Detail, string ProgramId, string File) Cause;
        public readonly List<(DateTimeOffset Time, Rejection Rejection, string ProgramId, string File)> Waiting = [];
        /// <summary>Decided: заморозить или отпустить, уже решено. До этого он стоит на миг, пока его разглядывают.</summary>
        public bool Unsigned, Adopted, Decided;
        public IReadOnlyList<ProcessInfo> Ancestry = [];
        public IReadOnlyList<string> Connections = [];
        public DateTimeOffset FirstSeen;
        public List<(int Pid, SafeProcessHandle Handle)> Frozen = [];
        public bool Silent, Closed;
        public RegisteredWaitHandle? Wait;
    }

    public Incidents(GuardSettings settings, FirstSeen firstSeen, QuarantineStore quarantine, IReadOnlyList<string>? ours = null, string? frozenList = null, Action<string>? log = null, TimeSpan? signatureLimit = null)
    {
        _signatureLimit = signatureLimit ?? TimeSpan.FromSeconds(10);
        _ours = ours ?? [];
        _saved = new FrozenList(frozenList);
        _log = log ?? (m => Trace.TraceError(m));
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
                    _log("отказ не дошёл: " + ex);
                }
            }
        });
    }

    public void Report(int pid, Rejection rejection, string programId, string file)
    {
        var incident = Get(pid);
        Task? study;
        lock (incident)
        {
            if (incident.Closed)
                return;
            if (incident.Study is null)
                Meet(incident, rejection, programId, file);
            if (incident.Silent)
                return;
            if (incident.Info is not null)
            {
                Send(incident, DateTimeOffset.Now, rejection, programId, file);
                return;
            }

            if (incident.Waiting.Count < MostWaiting)
                incident.Waiting.Add((DateTimeOffset.Now, rejection, programId, file));
            // Ждёт только первая просьба: остальные заняли бы потоки тома, а с ними и программу под охраной.
            study = incident.Waiting.Count == 1 ? incident.Study : null;
        }

        // Пока он ждёт ответа, он жив, и его родителей и соединения ещё видно.
        study?.Wait(StudyInRequest);
    }

    private void Send(Incident incident, DateTimeOffset time, Rejection rejection, string programId, string file)
    {
        var attempt = new DenialAttempt(time, incident.Info!, programId, file, incident.FirstSeen, incident.Ancestry, incident.Frozen.Count > 0, incident.Connections)
        {
            Reason = rejection.Reason, Detail = rejection.Detail,
        };
        _queue.Writer.TryWrite(() => Denied?.Invoke(attempt));
    }

    // Первая встреча. Мы внутри запроса к тому, поэтому его файлы здесь не открываем: он мог бы нас в них задержать.
    private void Meet(Incident incident, Rejection rejection, string programId, string file)
    {
        var pid = incident.Key.Pid;
        incident.Cause = (rejection.Reason, rejection.Detail, programId, file);
        incident.Path = incident.Process is { } process ? Processes.ImagePath(process) : null;
        // Установленных не трогаем и на миг: подпись проверяет служба Windows, а файл смотрит антивирус, и мы ждали бы
        // тех, кого сами остановили. Окажется без подписи, заморозим после проверки.
        if (_settings.FreezeUnsignedPrograms && (rejection.Reason is DenialReason.OtherProgram or DenialReason.Decoy && incident.Path is { } path && !Signatures.IsInstalled(path) || IsScript(incident)))
        {
            // Запись раньше заморозки: завершат нас сразу после неё, и отпустить его было бы некому.
            _saved.Set(new(pid, incident.Key.StartTime, rejection.Reason, rejection.Detail, programId, file, [incident.Key], Sure: false));
            incident.Frozen = Freeze(pid, _ours);
            if (incident.Frozen.Count > 0)
                Save(incident, sure: false);
            else
                _saved.Remove(incident.Key);
        }

        Watch(incident);
        StartStudy(incident);
    }

    // Приманку открывает сценарий: сам интерпретатор подписан, и подпись тут ни о чём не говорит.
    private static bool IsScript(Incident incident) =>
        incident.Cause.Reason == DenialReason.Decoy && incident.Path is { } path && TheftSignsReader.IsRunner(path);

    // Заходят всюду сами по себе: показывают папку, ищут, проверяют на вирусы. Остальных из Windows пишем в журнал.
    private static readonly HashSet<string> Strollers = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe", "SearchIndexer.exe", "SearchProtocolHost.exe", "SearchFilterHost.exe", "MsMpEng.exe", "MpCmdRun.exe", "MpDefenderCoreService.exe",
    };

    private void StartStudy(Incident incident) =>
        incident.Study = Task.Factory.StartNew(() => Background.Run(() => Examine(incident), _log), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private void Watch(Incident incident)
    {
        if (incident.Process is null)
            return;
        var handle = new ManualResetEvent(false) { SafeWaitHandle = new SafeWaitHandle(incident.Process.DangerousGetHandle(), false) };
        incident.Wait = ThreadPool.RegisterWaitForSingleObject(handle, (_, _) => Background.Run(() => Close(incident), _log), null, -1, true);
    }

    private void Resume(Incident incident)
    {
        foreach (var (_, handle) in incident.Frozen)
        {
            Native.NtResumeProcess(handle);
            handle.Dispose();
        }

        incident.Frozen = [];
        _saved.Remove(incident.Key);
    }

    private void Save(Incident incident, bool sure = true) => _saved.Set(new(incident.Key.Pid, incident.Key.StartTime, incident.Cause.Reason, incident.Cause.Detail, incident.Cause.ProgramId, incident.Cause.File,
        [.. incident.Frozen.Where(f => Processes.StartTime(f.Handle) is not null).Select(f => new ProcessKey(f.Pid, DateTimeOffset.FromFileTime(Processes.StartTime(f.Handle)!.Value)))], sure));

    /// <summary>Замороженные прошлым стражем: приостановки хранит сама Windows, нам остаётся взять их себе.</summary>
    public void Adopt()
    {
        foreach (var old in _saved.Load())
        {
            var tree = new List<(int Pid, SafeProcessHandle Handle)>();
            foreach (var key in old.Tree)
            {
                var handle = Processes.Open(key.Pid, Native.ProcessSuspendResume | Native.ProcessTerminate | Native.ProcessQueryLimited);
                if (!handle.IsInvalid && Processes.StartTime(handle) is { } start && DateTimeOffset.FromFileTime(start) == key.StartTime)
                    tree.Add((key.Pid, handle));
                else
                    handle.Dispose();
            }

            // Его только разглядывали. Полезет снова, встретим заново.
            if (!old.Sure)
            {
                foreach (var (_, handle) in tree)
                {
                    Native.NtResumeProcess(handle);
                    handle.Dispose();
                }

                _saved.Remove(new(old.Pid, old.StartTime));
                continue;
            }

            if (tree.All(t => t.Pid != old.Pid))
            {
                // Самого завершили, пока нас не было: потомков, как и при живом страже, следом.
                foreach (var (_, handle) in tree)
                {
                    Native.TerminateProcess(handle, 1);
                    handle.Dispose();
                }

                _saved.Remove(new(old.Pid, old.StartTime));
                continue;
            }

            var incident = Get(old.Pid);
            lock (incident)
            {
                incident.Adopted = incident.Decided = true;
                incident.Frozen = tree;
                incident.Cause = (old.Reason, old.Detail, old.ProgramId, old.File);
                incident.Path = incident.Process is { } process ? Processes.ImagePath(process) : null;
                incident.Waiting.Add((DateTimeOffset.Now, new Rejection(old.Reason, old.Detail), old.ProgramId, old.File));
                Watch(incident);
                StartStudy(incident);
            }

            _log($"заморожен ещё прошлым стражем: {incident.Path}, pid {old.Pid}");
        }
    }

    /// <summary>Кто останется заморожен, если охраны больше не будет.</summary>
    public IReadOnlyList<string> FrozenNames => [.. _all.Values.Where(i => i is { Decided: true, Frozen.Count: > 0 }).Select(i => $"{i.Path}, pid {i.Key.Pid}")];

    public IReadOnlyList<ProcessKey> Frozen => [.. _all.Values.Where(i => i.Frozen.Count > 0).Select(i => i.Key)];

    /// <summary>Служба говорит, что этот процесс завершил охрану. Верим ей только в этом: подпись смотрим сами.</summary>
    /// <returns>Заморожен ли он.</returns>
    public bool Accuse(ProcessKey key, string guardPath, DenialReason reason = DenialReason.KilledGuard)
    {
        using (var process = Processes.Open(key.Pid, Native.ProcessQueryLimited))
        {
            if (process.IsInvalid || Processes.StartTime(process) is not { } start || DateTimeOffset.FromFileTime(start) != key.StartTime)
                return false;
        }

        var incident = Get(key.Pid);
        if (incident.Key != key)
        {
            Forget(incident);
            return false;
        }

        Task? study;
        lock (incident)
        {
            if (incident.Closed)
                return false;
            if (incident.Study is null)
                Meet(incident, new Rejection(reason), DenialAttempt.GuardItself, guardPath);
            study = incident.Study;
        }

        study?.Wait(AccuseLimit);
        lock (incident)
        {
            if (incident.Closed)
                return false;
            if (incident.Info is null)
            {
                // Разбор затянулся. Заморозит, значит, и расскажет.
                incident.Waiting.Add((DateTimeOffset.Now, new Rejection(reason), DenialAttempt.GuardItself, guardPath));
                return false;
            }

            if (incident.Frozen.Count == 0 && incident.Unsigned && _settings.FreezeUnsignedPrograms)
                incident.Frozen = Freeze(key.Pid, _ours);
            if (incident.Frozen.Count == 0)
                return false;
            incident.Cause = (reason, null, DenialAttempt.GuardItself, guardPath);
            Save(incident);
            Send(incident, DateTimeOffset.Now, new Rejection(reason), DenialAttempt.GuardItself, guardPath);
            return true;
        }
    }

    // Случай завели, а он не пригодился.
    private void Forget(Incident incident)
    {
        lock (incident)
        {
            if (incident.Study is not null || !_all.TryRemove(incident.Key, out _))
                return;
            incident.Closed = true;
            incident.Process?.Dispose();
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

    private void Examine(Incident incident)
    {
        var (pid, path) = (incident.Key.Pid, incident.Path);
        var look = path is null ? default : Signatures.Look(path, _signatureLimit);
        if (path is not null && !look.InTime)
            _log($"подпись {path} не прочиталась за {_signatureLimit.TotalSeconds:0} с");
        var unsigned = look.Unsigned && !_ours.Contains(path!, StringComparer.OrdinalIgnoreCase);
        // Не узнали: считаем, что может.
        var mayWrite = unsigned && incident.Cause.Reason is DenialReason.OtherProgram or DenialReason.Decoy or DenialReason.ChangedCode && (path!.StartsWith(@"\\", StringComparison.Ordinal)
            || MayWrite(path, pid)) && !IsCalm(path, pid, incident.Process);

        // Сначала решаем, потом собираем подробности: его родители тоже могут не дать себя прочитать.
        lock (incident)
            Background.Run(() => Decide(incident, unsigned, mayWrite), _log);

        IReadOnlyList<string> connections = [];
        var firstSeen = DateTimeOffset.Now;
        var parents = new System.Collections.Concurrent.ConcurrentQueue<ProcessInfo>();
        Background.Run(() => connections = Processes.Connections(pid), _log);
        Background.Run(() => Limited.Run("parents " + incident.Key, DetailsLimit, () => Processes.Ancestry(pid, parents.Enqueue), out _), _log);
        Background.Run(() =>
        {
            if (path is not null && Limited.Run("seen " + path, DetailsLimit, () => _firstSeen.Note(path), out var seen))
                firstSeen = seen;
        }, _log);

        lock (incident)
        {
            incident.Ancestry = [.. parents];
            incident.Connections = connections;
            incident.FirstSeen = firstSeen;
            incident.Info = new ProcessInfo(pid, incident.Key.StartTime, path ?? "?", look.Publisher);
            // Имени мало: вор назовётся explorer.exe. Молчим только о подписанном Microsoft.
            incident.Silent = path is not null && look.Publisher is "Microsoft Corporation" or "Microsoft Windows"
                && _settings.SilentDeny.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                || incident.Cause.Reason == DenialReason.Decoy && path is not null && Signatures.IsMicrosoft(look.Publisher) && Strollers.Contains(Path.GetFileName(path))
                || path is not null && incident.Cause.Reason == DenialReason.OtherProgram && IsQuiet?.Invoke(incident.Cause.ProgramId, path, look.Publisher) == true;
            if (!incident.Silent)
            {
                foreach (var (time, rejection, program, file) in incident.Waiting)
                {
                    // О мешавшем охране говорим, только если его остановили: решать иначе не о чем.
                    if (program != DenialAttempt.GuardItself || incident.Frozen.Count > 0)
                        Send(incident, time, rejection, program, file);
                }

                if (incident.Closed)
                    _queue.Writer.TryWrite(() => Exited?.Invoke(incident.Key));
            }

            incident.Waiting.Clear();
        }
    }

    // Человек вернул файл из карантина и просил больше не замораживать.
    private bool IsCalm(string path, int pid, SafeProcessHandle? process)
    {
        try
        {
            return Limited.Run("calm " + path, _signatureLimit, () => _quarantine.IsCalm(path, pid, process), out var calm) && calm;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log($"карантин о {path}: {ex.Message}");
            return false;
        }
    }

    private bool MayWrite(string path, int pid)
    {
        try
        {
            return !Limited.Run("rights " + path, RightsLimit, () => Processes.UserWritable(path, pid), out var writable) || writable;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log($"права на {path}: {ex.Message}");
            return true;
        }
    }

    // Под блокировкой случая.
    private void Decide(Incident incident, bool unsigned, bool mayWrite)
    {
        incident.Unsigned = unsigned;
        // Останавливаемся: его отпустит Dispose.
        if (incident.Closed || _stopped)
            return;
        incident.Decided = true;
        // Морозим новое и подозрительное: без подписи и из места, куда пишет пользователь. Остальным
        // хватает отказа. Свою программу с непрошедшей проверкой не морозим: сбой запер бы её саму.
        // Мешавшему самой охране хватит и отсутствия подписи: с правами администратора он мог лечь куда угодно.
        // shortcut: возраст программы и её хеш ещё не учитываем.
        var reason = incident.Cause.Reason;
        var freeze = incident.Adopted || _settings.FreezeUnsignedPrograms && (IsScript(incident) || unsigned
            && (reason is DenialReason.KilledGuard or DenialReason.TookPipe || reason is DenialReason.OtherProgram or DenialReason.Decoy or DenialReason.ChangedCode && mayWrite));
        if (!freeze)
            Resume(incident);
        else if (incident.Frozen.Count == 0)
            incident.Frozen = Freeze(incident.Key.Pid, _ours);
        if (incident.Frozen.Count > 0)
            Save(incident);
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

            incident.Frozen = [];
            _saved.Remove(incident.Key);
            // Не разглядели: о выходе скажем после отказа.
            if (incident.Info is not null && !incident.Silent)
                _queue.Writer.TryWrite(() => Exited?.Invoke(incident.Key));

            incident.Process?.Dispose();
        }

        _all.TryRemove(incident.Key, out _);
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
            if (incident.Closed || incident.Info is null || incident.Frozen.Count == 0)
                return new(false, "Программа уже не заморожена.");
            if (decision == UserDecision.ReleaseWithoutAccess)
            {
                // Дальше только отказы: замораживаем процесс лишь при первой встрече.
                Resume(incident);
                return GuardActionResult.Ok;
            }

            return Quarantine.Take(incident.Process!, incident.Info!, [.. incident.Frozen.Select(f => f.Handle)], _quarantine);
        }
    }

    private static bool IsOurs(int pid, IReadOnlyList<string> ours)
    {
        if (pid == Environment.ProcessId)
            return true;
        using var process = Processes.Open(pid, Native.ProcessQueryLimited);
        return !process.IsInvalid && Processes.ImagePath(process) is { } path && ours.Contains(path, StringComparer.OrdinalIgnoreCase);
    }

    // Процесс вместе с потомками. Повторяем, пока список растёт: потомок мог родиться во время обхода.
    internal static List<(int Pid, SafeProcessHandle Handle)> Freeze(int root, IReadOnlyList<string> ours)
    {
        // Замороженный страж хуже завершённого: тома не отвечают, и Windows его не перезапустит.
        if (IsOurs(root, ours))
            return [];
        var frozen = new List<(int Pid, SafeProcessHandle Handle)>();
        for (var round = 0; round < 5; round++)
        {
            var parents = Processes.Parents();
            var tree = new List<int> { root };
            for (var i = 0; i < tree.Count; i++)
            {
                foreach (var (child, parent) in parents)
                {
                    if (parent == tree[i] && !tree.Contains(child) && Processes.StartedAfter(child, tree[i]) && !IsOurs(child, ours))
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

    /// <summary>Кого заморозили по делу, тех подхватит следующий страж. Кого только разглядывали, отпускаем.</summary>
    public void Dispose()
    {
        _stopped = true;
        foreach (var incident in _all.Values)
        {
            lock (incident)
            {
                if (!incident.Decided && incident.Frozen.Count > 0)
                    Resume(incident);
            }
        }

        _queue.Writer.TryComplete();
    }
}
