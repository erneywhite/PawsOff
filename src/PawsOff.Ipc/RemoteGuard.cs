using System.Collections.Concurrent;
using System.Threading.Channels;
using PawsOff.Core;

namespace PawsOff.Ipc;

/// <summary>
/// Страж глазами службы: та же охрана, только в другом процессе. Связь пропала, значит, служба
/// подключается заново, а папки всё это время под охраной.
/// </summary>
/// <param name="missing">Стража нет несколько секунд: попробовать его запустить.</param>
public sealed class RemoteGuard(string pipeName = GuardServer.PipeName, bool requireSystemServer = true, Action<string>? log = null, Action? missing = null)
    : IVaultGuard, IAccess
{
    private static readonly TimeSpan FirstWait = TimeSpan.FromSeconds(15), Answer = TimeSpan.FromSeconds(30), LongAnswer = TimeSpan.FromMinutes(30), PingEvery = TimeSpan.FromSeconds(5), PingAnswer = TimeSpan.FromSeconds(15), Retry = TimeSpan.FromMilliseconds(300), Patience = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<IpcMessage>> _asked = new();
    // Обработчики событий сами просят стража, поэтому выполняются не в потоке чтения.
    private readonly Channel<Action> _events = Channel.CreateUnbounded<Action>(new() { SingleReader = true });
    private readonly TaskCompletionSource _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HashSet<ProcessKey> _frozen = [];
    // Пока связи не было, о PIN не знаем ничего. «Не задан» открыло бы мастер настройки.
    private volatile GuardState _state = new([], [], new(), new(true, false), false, [], DecoyInfo.None);
    private volatile PipeClient? _client;
    private volatile bool _paused;
    private Task? _loop;
    private int _guardPid;
    private DateTimeOffset _guardStart;
    private volatile bool _silent;
    private int _lastId;
    private ProcessKey? _impostor;
    private volatile IReadOnlyList<ProcessKey> _windows = [];

    public event Action<DenialAttempt>? Denied;
    public event Action<ProcessKey>? ProcessExited;
    public event Action<ProtectedProgramState>? ProgramChanged;
    public event Action<DecoyInfo>? DecoysChanged;
    public event Action<SelfEventKind>? Happened;

    /// <summary>Запись для журнала о программе, которую сторожим: путь её exe.</summary>
    public event Action<SelfEventKind, string>? Noted;

    /// <summary>Прошлый страж кончил не по-хорошему: упал или завершили. Номер его процесса и время, раньше которого он не работал.</summary>
    public event Action<SelfEventKind, int, DateTime>? Broken;

    public event Action<AccessState>? StateChanged;

    /// <summary>Связь пропала: стража завершили, он упал или его остановили. Номер его процесса и время запуска.</summary>
    public event Action<int, DateTime>? Lost;

    /// <summary>Страж перезапустился и паузу забыл.</summary>
    public event Action? PauseLost;

    /// <summary>Аварийный выход: охраны больше нет.</summary>
    public event Action? Ended;

    /// <summary>Установщик меняет файлы программы, или перестал.</summary>
    public event Action? UpdatingChanged;
    public bool Updating => _state.Updating;

    public bool IsConnected => _client is not null;
    public IReadOnlyList<ProtectedProgramState> Programs => _state.Programs;
    public GuardSettings Settings => _state.Settings;
    public DecoyInfo Decoys => _state.Decoys;
    public VaultMap Vaults => new(_state.Vaults);
    public AccessState State => _state.Access;

    public void Start()
    {
        _ = Task.Run(async () =>
        {
            await foreach (var act in _events.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    act();
                }
                catch (Exception ex)
                {
                    log?.Invoke("новость от стража: " + ex);
                }
            }
        });
        _loop = Task.Run(() => LoopAsync(_stop.Token));
        _ = Task.Run(() => PingAsync(_stop.Token));
        // Без него служба решила бы, что под охраной ничего нет.
        if (!_connected.Task.Wait(FirstWait))
            log?.Invoke("страж не отвечает, жду дальше");
    }

    // Страж может и жить, и не отвечать: зависнуть или оказаться замороженным. Перезапускать его не нам, это уронило бы
    // программы под охраной, но человек должен знать.
    private async Task PingAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await Task.Delay(PingEvery, ct).ConfigureAwait(false);
                if (_client is not { } client)
                    continue;
                var alive = await AskAsync(id => new GuardPing(id), PingAnswer, ct).ConfigureAwait(false) is DecisionResult { Success: true };
                if (_client != client || alive != _silent)
                    continue;
                _silent = !alive;
                log?.Invoke(alive ? "страж снова отвечает" : "страж на связи, но не отвечает");
                if (alive)
                    TellPrograms(_state);
                else
                    TellNoGuard();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void TellNoGuard()
    {
        var broken = _state with { Programs = [.. _state.Programs.Select(p => p with { Status = ProtectionStatus.Error, Problem = GuardProblem.NoGuard })] };
        _state = broken;
        TellPrograms(broken);
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        var lostAt = Environment.TickCount64;
        var told = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var client = await PipeClient.ConnectAsync(pipeName, requireSystemServer, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                if (await client.ReadAsync(ct).ConfigureAwait(false) is GuardState first)
                {
                    Adopt(first, client);
                    told = false;
                    while (await client.ReadAsync(ct).ConfigureAwait(false) is { } message)
                        Take(message);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException or IpcProtocolException or ObjectDisposedException)
            {
                if (ex is UnauthorizedAccessException or IpcProtocolException)
                {
                    log?.Invoke("страж: " + ex.Message);
                    // Скажем стражу, как только найдём его самого: мы подключились первыми, и ему занявшего уже не увидеть.
                    if (ex.Data[PipeClient.Impostor] is ProcessKey other)
                        _impostor = other;
                }
            }

            if (_client is not null)
            {
                _client = null;
                lostAt = Environment.TickCount64;
                log?.Invoke("связь со стражем пропала");
                var (pid, start) = (_guardPid, _guardStart.UtcDateTime);
                _events.Writer.TryWrite(() => Lost?.Invoke(pid, start));
                foreach (var id in _asked.Keys)
                {
                    if (_asked.TryRemove(id, out var waiting))
                        waiting.TrySetException(new IOException("страж не ответил"));
                }
            }

            // Перезапуск занимает меньше секунды, пугать из-за него незачем.
            if (Environment.TickCount64 - lostAt > Patience.TotalMilliseconds)
            {
                missing?.Invoke();
                lostAt = Environment.TickCount64;
                if (!told)
                {
                    told = true;
                    TellNoGuard();
                }
            }

            try
            {
                await Task.Delay(Retry, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void Adopt(GuardState state, PipeClient client)
    {
        var pid = client.ServerPid;
        if (pid != _guardPid)
        {
            // Кого из замороженных прошлым стражем новый не подхватил, тех уже нет.
            foreach (var key in _frozen.Except(state.Frozen).ToArray())
            {
                _frozen.Remove(key);
                _events.Writer.TryWrite(() => ProcessExited?.Invoke(key));
            }
        }

        _guardPid = pid;
        // Не сказали: раньше подключения мы его всё равно не знали.
        _guardStart = ProcessClock.Of(pid) ?? DateTimeOffset.UtcNow;
        _silent = false;
        var wasUpdating = _state.Updating;
        _state = state;
        if (wasUpdating != state.Updating)
            _events.Writer.TryWrite(() => UpdatingChanged?.Invoke());
        _events.Writer.TryWrite(() => StateChanged?.Invoke(state.Access));
        _events.Writer.TryWrite(() => DecoysChanged?.Invoke(state.Decoys));
        _client = client;
        log?.Invoke($"страж на связи, pid {pid}, программ {state.Programs.Count}");
        if (state.Paused && !_paused)
            // Служба запустилась заново, а с ней и окно: охрану на паузе не оставляем.
            _events.Writer.TryWrite(() => SetPaused(false));
        else if (_paused && !state.Paused)
            _events.Writer.TryWrite(() => PauseLost?.Invoke());
        if (_impostor is { } other)
        {
            _impostor = null;
            _events.Writer.TryWrite(() => Accuse(other, DenialReason.TookPipe));
        }

        TellWindows();
        TellPrograms(state);
        _connected.TrySetResult();
    }

    private void TellPrograms(GuardState state)
    {
        foreach (var program in state.Programs)
            _events.Writer.TryWrite(() => ProgramChanged?.Invoke(program));
    }

    private void Take(IpcMessage message)
    {
        switch (message)
        {
            case GuardState state:
                var before = _state;
                _state = state;
                if (!before.Decoys.Same(state.Decoys))
                    _events.Writer.TryWrite(() => DecoysChanged?.Invoke(state.Decoys));
                if (before.Updating != state.Updating)
                    _events.Writer.TryWrite(() => UpdatingChanged?.Invoke());
                if (before.Access != state.Access)
                    _events.Writer.TryWrite(() => StateChanged?.Invoke(state.Access));
                // Страж сам закончил паузу: вышло время или кто-то вошёл в Windows.
                if (_paused && before.Paused && !state.Paused)
                    _events.Writer.TryWrite(() => PauseLost?.Invoke());
                break;
            case ProgramChanged changed:
                _events.Writer.TryWrite(() => ProgramChanged?.Invoke(changed.Program));
                break;
            case GuardDenied denied:
                // Страж повторяет замороженных при каждом подключении.
                if (!denied.Attempt.Frozen || _frozen.Add(denied.Attempt.Process.Key))
                    _events.Writer.TryWrite(() => Denied?.Invoke(denied.Attempt));
                break;
            case GuardExited exited:
                var key = new ProcessKey(exited.Pid, exited.StartTime);
                _frozen.Remove(key);
                _events.Writer.TryWrite(() => ProcessExited?.Invoke(key));
                break;
            case GuardNote { Exe: { } exe } note:
                _events.Writer.TryWrite(() => Noted?.Invoke(note.Kind, exe));
                break;
            case GuardNote { Pid: { } old } note:
                _events.Writer.TryWrite(() => Broken?.Invoke(note.Kind, old, note.Since.UtcDateTime));
                break;
            case GuardNote note:
                _events.Writer.TryWrite(() => Happened?.Invoke(note.Kind));
                break;
            case GuardEnded:
                _events.Writer.TryWrite(() => Ended?.Invoke());
                break;
            case DecisionResult result when _asked.TryRemove(result.RequestId, out var waiting):
                waiting.TrySetResult(result);
                break;
        }
    }

    private async Task<IpcMessage?> AskAsync(Func<int, IpcMessage> ask, TimeSpan limit, CancellationToken ct = default)
    {
        if (_client is not { } client)
            return null;
        var id = Interlocked.Increment(ref _lastId);
        var waiting = new TaskCompletionSource<IpcMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _asked[id] = waiting;
        try
        {
            // Зависший страж не читает, и запись встала бы навсегда. Прерывать её нельзя: оборвалась бы на полуслове.
            await client.SendAsync(ask(id), CancellationToken.None).WaitAsync(limit, ct).ConfigureAwait(false);
            return await waiting.Task.WaitAsync(limit, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException or InvalidOperationException or IpcProtocolException)
        {
            log?.Invoke("просьба к стражу: " + ex.Message);
            return null;
        }
        finally
        {
            _asked.TryRemove(id, out _);
        }
    }

    private async Task<GuardActionResult> DoAsync(Func<int, IpcMessage> ask, CancellationToken ct = default, TimeSpan? limit = null) =>
        await AskAsync(ask, limit ?? Answer, ct).ConfigureAwait(false) is DecisionResult answer ? new(answer.Success, answer.Message) : new(false, GuardProblem.NoGuard);

    public GuardActionResult Add(GuardRequest request) => DoAsync(id => new GuardAdd(id, request), limit: LongAnswer).GetAwaiter().GetResult();
    public GuardActionResult Remove(string id) => RemoveAll([id]);
    public GuardActionResult RemoveAll(IReadOnlyList<string> ids) => DoAsync(r => new GuardRemove(r, ids), limit: LongAnswer).GetAwaiter().GetResult();
    public GuardActionResult Trust(string id, IReadOnlyCollection<string> hashes) => DoAsync(r => new GuardTrust(r, id, [.. hashes]), limit: LongAnswer).GetAwaiter().GetResult();

    public GuardActionResult Clear(string id) => DoAsync(r => new GuardClear(r, id), limit: LongAnswer).GetAwaiter().GetResult();

    public GuardActionResult SetDecoys(bool on) => DoAsync(r => new GuardDecoys(r, on), limit: LongAnswer).GetAwaiter().GetResult();

    public bool SetPaused(bool paused)
    {
        // Включаем сами, а не страж: новость о конце паузы не для нас. Не вышло: без связи он вернёт охрану и так.
        if (!paused)
            _paused = false;
        var done = DoAsync(r => new GuardPause(r, paused)).GetAwaiter().GetResult().Success;
        if (paused && done)
            _paused = true;
        return done;
    }

    public IReadOnlyList<ProcessKey> Frozen => _state.Frozen;

    public Task<GuardActionResult> ApplyAsync(ProcessKey process, UserDecision decision, CancellationToken ct = default) =>
        DoAsync(r => new GuardApply(r, process.Pid, process.StartTime, decision), ct);

    public GuardActionResult Accuse(ProcessKey process, DenialReason reason = DenialReason.KilledGuard) =>
        DoAsync(r => new GuardAccuse(r, process.Pid, process.StartTime, reason)).GetAwaiter().GetResult();

    public bool IsAllowed(PinAction action) => DoAsync(r => new GuardAllowed(r, action)).GetAwaiter().GetResult().Success;

    /// <summary>Сказать стражу, от каких окон принимать PIN. Ответа не ждём: окно в это время ещё стоит.</summary>
    public void SetWindows(IReadOnlyList<ProcessKey> windows)
    {
        _windows = windows;
        TellWindows();
    }

    // Не ждём и не через очередь новостей: окно уже запускается и сразу пойдёт к стражу.
    private void TellWindows() => _ = DoAsync(r => new GuardWindows(r, _windows));

    public void Dispose()
    {
        _stop.Cancel();
        try
        {
            _loop?.Wait(TimeSpan.FromSeconds(3));
        }
        catch (AggregateException)
        {
        }

        _events.Writer.TryComplete();
    }
}
