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
    private static readonly TimeSpan FirstWait = TimeSpan.FromSeconds(15), Answer = TimeSpan.FromSeconds(30), Retry = TimeSpan.FromMilliseconds(300), Patience = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<IpcMessage>> _asked = new();
    // Обработчики событий сами просят стража, поэтому выполняются не в потоке чтения.
    private readonly Channel<Action> _events = Channel.CreateUnbounded<Action>(new() { SingleReader = true });
    private readonly TaskCompletionSource _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HashSet<ProcessKey> _frozen = [];
    private volatile GuardState _state = new([], [], new(), new(false, false), false);
    private volatile PipeClient? _client;
    private volatile bool _paused;
    private Task? _loop;
    private int _guardPid;
    private int _lastId;
    private volatile IReadOnlyList<int> _windows = [];

    public event Action<DenialAttempt>? Denied;
    public event Action<ProcessKey>? ProcessExited;
    public event Action<ProtectedProgramState>? ProgramChanged;
    public event Action<SelfEventKind>? Happened;

    /// <summary>Прошлый страж кончил не по-хорошему: упал или завершили. Номер его процесса.</summary>
    public event Action<SelfEventKind, int>? Broken;

    /// <summary>Связь пропала: стража завершили, он упал или его остановили. Номер его процесса.</summary>
    public event Action<int>? Lost;

    /// <summary>Страж перезапустился и паузу забыл.</summary>
    public event Action? PauseLost;

    /// <summary>Аварийный выход: охраны больше нет.</summary>
    public event Action? Ended;

    public bool IsConnected => _client is not null;
    public IReadOnlyList<ProtectedProgramState> Programs => _state.Programs;
    public GuardSettings Settings => _state.Settings;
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
        // Без него служба решила бы, что под охраной ничего нет.
        if (!_connected.Task.Wait(FirstWait))
            log?.Invoke("страж не отвечает, жду дальше");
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
                    log?.Invoke("страж: " + ex.Message);
            }

            if (_client is not null)
            {
                _client = null;
                lostAt = Environment.TickCount64;
                log?.Invoke("связь со стражем пропала");
                var pid = _guardPid;
                _events.Writer.TryWrite(() => Lost?.Invoke(pid));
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
                    var broken = _state with { Programs = [.. _state.Programs.Select(p => p with { Status = ProtectionStatus.Error, Problem = GuardProblem.NoGuard })] };
                    _state = broken;
                    TellPrograms(broken);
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
            // Замороженных прошлым стражем новый не знает, решать по ним нечего.
            foreach (var key in _frozen)
                _events.Writer.TryWrite(() => ProcessExited?.Invoke(key));
            _frozen.Clear();
        }

        _guardPid = pid;
        _state = state;
        _client = client;
        log?.Invoke($"страж на связи, pid {pid}, программ {state.Programs.Count}");
        if (state.Paused && !_paused)
            // Служба запустилась заново, а с ней и окно: охрану на паузе не оставляем.
            _events.Writer.TryWrite(() => SetPaused(false));
        else if (_paused && !state.Paused)
            _events.Writer.TryWrite(() => PauseLost?.Invoke());
        _events.Writer.TryWrite(() => SetWindows(_windows));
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
                _state = state;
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
            case GuardNote { Pid: { } old } note:
                _events.Writer.TryWrite(() => Broken?.Invoke(note.Kind, old));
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

    private async Task<IpcMessage?> AskAsync(Func<int, IpcMessage> ask, CancellationToken ct = default)
    {
        if (_client is not { } client)
            return null;
        var id = Interlocked.Increment(ref _lastId);
        var waiting = new TaskCompletionSource<IpcMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _asked[id] = waiting;
        try
        {
            await client.SendAsync(ask(id), ct).ConfigureAwait(false);
            return await waiting.Task.WaitAsync(Answer, ct).ConfigureAwait(false);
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

    private async Task<GuardActionResult> DoAsync(Func<int, IpcMessage> ask, CancellationToken ct = default) =>
        await AskAsync(ask, ct).ConfigureAwait(false) is DecisionResult answer ? new(answer.Success, answer.Message) : new(false, GuardProblem.NoGuard);

    public GuardActionResult Add(GuardRequest request) => DoAsync(id => new GuardAdd(id, request)).GetAwaiter().GetResult();
    public GuardActionResult Remove(string id) => DoAsync(r => new GuardRemove(r, id)).GetAwaiter().GetResult();
    public GuardActionResult Trust(string id, IReadOnlyCollection<string> hashes) => DoAsync(r => new GuardTrust(r, id, [.. hashes])).GetAwaiter().GetResult();

    public void SetPaused(bool paused)
    {
        // Не вышло включить: страж без связи охраняет и так, а паузу он сам не начинает.
        if (DoAsync(r => new GuardPause(r, paused)).GetAwaiter().GetResult().Success || !paused)
            _paused = paused;
    }

    public Task<GuardActionResult> ApplyAsync(ProcessKey process, UserDecision decision, CancellationToken ct = default) =>
        DoAsync(r => new GuardApply(r, process.Pid, process.StartTime, decision), ct);

    public GuardActionResult Accuse(ProcessKey process) => DoAsync(r => new GuardAccuse(r, process.Pid, process.StartTime)).GetAwaiter().GetResult();

    public bool IsAllowed(PinAction action) => DoAsync(r => new GuardAllowed(r, action)).GetAwaiter().GetResult().Success;

    /// <summary>Сказать стражу, от каких окон принимать PIN.</summary>
    public void SetWindows(IReadOnlyList<int> pids)
    {
        _windows = pids;
        DoAsync(r => new GuardWindows(r, pids)).GetAwaiter().GetResult();
    }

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
