using System.Collections.Concurrent;
using PawsOff.Core;
using PawsOff.Ipc;

namespace PawsOff.App.Backend;

/// <summary>Связь со службой с переподключением.</summary>
public sealed class PipeGuardClient(string pipeName, bool requireSystemServer) : IGuardClient
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(15);

    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<GuardActionResult>> _pending = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<PinResult>> _pendingPins = new();
    private volatile PipeClient? _client;
    private int _requestId;

    public event Action<bool>? ConnectionChanged;
    public event Action<IReadOnlyList<ProtectedProgramState>, GuardSettings>? SnapshotStarted;
    public event Action<DenialEvent>? EventChanged;
    public event Action<ProtectedProgramState>? ProgramChanged;
    public event Action<AccessState>? AccessChanged;
    public event Action<SelfEvent>? SelfChanged;
    public event Action<ProgramList>? ProgramsFound;

    public void Start() => _ = Task.Run(RunAsync);

    private async Task RunAsync()
    {
        var ct = _stop.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var client = await PipeClient.ConnectAsync(pipeName, requireSystemServer, ct: ct);
                await client.SendAsync(new GetSnapshot(), ct);
                _client = client;
                ConnectionChanged?.Invoke(true);
                while (await client.ReadAsync(ct) is { } message)
                    Handle(message);
            }
            catch (Exception)
            {
                // Службы нет, она перезапускается или прислала непонятное: пробуем снова.
            }

            _client = null;
            FailPending();
            if (ct.IsCancellationRequested)
                return;
            ConnectionChanged?.Invoke(false);
            try
            {
                await Task.Delay(RetryDelay, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private void Handle(IpcMessage message)
    {
        switch (message)
        {
            case Snapshot s:
                SnapshotStarted?.Invoke(s.Programs, s.Settings);
                AccessChanged?.Invoke(s.Access);
                break;
            case EventChanged e:
                EventChanged?.Invoke(e.Event);
                break;
            case SelfChanged e:
                SelfChanged?.Invoke(e.Event);
                break;
            case Programs p:
                ProgramsFound?.Invoke(p.List);
                break;
            case ProgramChanged p:
                ProgramChanged?.Invoke(p.Program);
                break;
            case PinAnswer a:
                AccessChanged?.Invoke(a.Access);
                if (_pendingPins.TryRemove(a.RequestId, out var asked))
                    asked.TrySetResult(a.Result);
                break;
            case DecisionResult r:
                if (_pending.TryRemove(r.RequestId, out var waiter))
                    waiter.TrySetResult(new GuardActionResult(r.Success, r.Message));
                break;
        }
    }

    public Task<GuardActionResult> DecideAsync(Guid eventId, UserDecision decision) => ActAsync(id => new Decide(id, eventId, decision));

    public Task<GuardActionResult> GuardProgramAsync(string id) => ActAsync(request => new GuardProgram(request, id));

    public Task<GuardActionResult> KeepMoveAsync(string id) => ActAsync(request => new KeepMove(request, id));

    // Запрос ограничен 16 КБ: длинный список делим.
    public async Task<GuardActionResult> AddPlacesAsync(IReadOnlyList<string> paths)
    {
        var result = GuardActionResult.Ok;
        foreach (var part in paths.Where(p => p.Length < 1000).Chunk(5))
        {
            result = await ActAsync(id => new AddPlaces(id, part));
            if (!result.Success)
                break;
        }

        return result;
    }

    public async void FindPrograms()
    {
        try
        {
            if (_client is { } client)
                await client.SendAsync(new GetPrograms(), _stop.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // Связь пропала: после переподключения окно попросит список снова.
        }
    }

    private async Task<GuardActionResult> ActAsync(Func<int, IpcMessage> message)
    {
        if (_client is not { } client)
            return new(false, Loc.T("Error_NoConnection"));

        var id = Interlocked.Increment(ref _requestId);
        var waiter = new TaskCompletionSource<GuardActionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = waiter;
        try
        {
            await client.SendAsync(message(id), _stop.Token);
            return await waiter.Task.WaitAsync(AnswerTimeout, _stop.Token);
        }
        catch (TimeoutException)
        {
            return new(false, Loc.T("Error_Timeout"));
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            return new(false, Loc.T("Error_NoConnection"));
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public Task<PinResult> SetPinAsync(string? oldPin, string newPin) => AskAsync(id => new SetPin(id, oldPin, newPin));
    public Task<PinResult> SkipProgramsAsync(IReadOnlyList<string> ids, string pin) => AskAsync(id => new SkipPrograms(id, ids, pin));
    public Task<PinResult> TrustPluginsAsync(string id, IReadOnlyList<string> hashes, string pin) => AskAsync(r => new TrustPlugins(r, id, hashes, pin));
    public Task<PinResult> PauseGuardAsync(string pin) => AskAsync(id => new PauseGuard(id, pin));
    public Task<PinResult> NewRecoveryKeyAsync(string pin) => AskAsync(id => new NewRecoveryKey(id, pin));
    public Task<PinResult> ConfirmRecoveryKeyAsync(string key) => AskAsync(id => new ConfirmRecoveryKey(id, key));

    private async Task<PinResult> AskAsync(Func<int, IpcMessage> message)
    {
        var unavailable = new PinResult(PinOutcome.Unavailable);
        if (_client is not { } client)
            return unavailable;
        var id = Interlocked.Increment(ref _requestId);
        var waiter = new TaskCompletionSource<PinResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingPins[id] = waiter;
        try
        {
            await client.SendAsync(message(id), _stop.Token);
            return await waiter.Task.WaitAsync(AnswerTimeout, _stop.Token);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            return unavailable;
        }
        finally
        {
            _pendingPins.TryRemove(id, out _);
        }
    }

    private void FailPending()
    {
        foreach (var id in _pendingPins.Keys)
        {
            if (_pendingPins.TryRemove(id, out var asked))
                asked.TrySetResult(new PinResult(PinOutcome.Unavailable));
        }

        foreach (var id in _pending.Keys)
        {
            if (_pending.TryRemove(id, out var waiter))
                waiter.TrySetResult(new GuardActionResult(false, Loc.T("Error_NoConnection")));
        }
    }

    public void Dispose() => _stop.Cancel();
}
