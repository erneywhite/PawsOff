using System.Collections.Concurrent;
using PawsOff.Core;
using PawsOff.Ipc;

namespace PawsOff.App.Backend;

/// <summary>Связь со службой с переподключением.</summary>
public sealed class PipeGuardClient(string pipeName, bool requireSystemServer) : IGuardClient
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(45);
    // Дольше, чем служба ждёт стража: большую папку он переносит минутами.
    private static readonly TimeSpan LongTimeout = TimeSpan.FromMinutes(31);

    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<GuardActionResult>> _pending = new();
    private readonly PinClient _pin = new(PinServer.NameFor(pipeName), requireSystemServer);
    private volatile PipeClient? _client;

    public ISafeClient Safe => _pin;
    public IQuarantineClient Quarantine => _pin;

    private int _requestId;

    public event Action<bool>? ConnectionChanged;
    public event Action<IReadOnlyList<ProtectedProgramState>, GuardSettings>? SnapshotStarted;
    public event Action<DenialEvent>? EventChanged;
    public event Action<ProtectedProgramState>? ProgramChanged;
    public event Action<AccessState>? AccessChanged;
    public event Action? Forged;
    public event Action<SelfEvent>? SelfChanged;
    public event Action<DecoyInfo>? DecoysChanged;
    public event Action<ProgramList>? ProgramsFound;

    public void Start()
    {
        _pin.AccessChanged += state => AccessChanged?.Invoke(state);
        _pin.Alarmed += () => Forged?.Invoke();
        _pin.Start();
        _ = Task.Run(RunAsync);
    }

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
            case AccessNow now:
                AccessChanged?.Invoke(now.Access);
                break;
            case EventChanged e:
                EventChanged?.Invoke(e.Event);
                break;
            case DecoysNow d:
                DecoysChanged?.Invoke(d.Decoys);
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
            case DecisionResult r:
                if (_pending.TryRemove(r.RequestId, out var waiter))
                    waiter.TrySetResult(new GuardActionResult(r.Success, r.Message));
                break;
        }
    }

    public Task<GuardActionResult> DecideAsync(Guid eventId, UserDecision decision) => ActAsync(id => new Decide(id, eventId, decision));

    public Task<GuardActionResult> GuardProgramAsync(string id) => ActAsync(request => new GuardProgram(request, id), LongTimeout);

    public Task<GuardActionResult> KeepMoveAsync(string id) => ActAsync(request => new KeepMove(request, id), LongTimeout);

    // Запрос ограничен 16 КБ: длинный список делим.
    public async Task<GuardActionResult> AddPlacesAsync(IReadOnlyList<string> paths)
    {
        var result = GuardActionResult.Ok;
        foreach (var part in paths.Where(p => p.Length < 1000).Chunk(5))
        {
            result = await ActAsync(id => new AddPlaces(id, part), LongTimeout);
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

    private async Task<GuardActionResult> ActAsync(Func<int, IpcMessage> message, TimeSpan? limit = null)
    {
        if (_client is not { } client)
            return new(false, Loc.T("Error_NoConnection"));

        var id = Interlocked.Increment(ref _requestId);
        var waiter = new TaskCompletionSource<GuardActionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = waiter;
        try
        {
            await client.SendAsync(message(id), _stop.Token);
            return await waiter.Task.WaitAsync(limit ?? AnswerTimeout, _stop.Token);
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

    public Task<PinResult> SetPinAsync(string? oldPin, string newPin) => _pin.AskAsync(id => new SetPin(id, oldPin, newPin));
    public Task<PinResult> NewRecoveryKeyAsync(string pin) => _pin.AskAsync(id => new NewRecoveryKey(id, pin));
    public Task<PinResult> ConfirmRecoveryKeyAsync(string key) => _pin.AskAsync(id => new ConfirmRecoveryKey(id, key));
    public Task<PinResult> SkipProgramsAsync(IReadOnlyList<string> ids, string pin) => AllowAsync(PinAction.Skip(ids), pin, id => new SkipPrograms(id, ids));
    public Task<PinResult> TrustPluginsAsync(string id, IReadOnlyList<string> hashes, string pin) => AllowAsync(PinAction.Trust(id, hashes), pin, r => new TrustPlugins(r, id, hashes));
    public Task<PinResult> ClearDataAsync(string id, string pin) => AllowAsync(PinAction.Clear(id), pin, r => new ClearData(r, id));
    public Task<GuardActionResult> PlaceDecoysAsync() => ActAsync(id => new SetDecoys(id, true));
    public Task<PinResult> RemoveDecoysAsync(string pin) => AllowAsync(PinAction.Decoys, pin, id => new SetDecoys(id, false));
    public Task<PinResult> PauseGuardAsync(string pin) => AllowAsync(PinAction.Pause, pin, id => new PauseGuard(id));

    // Стражу PIN и действие, службе потом одно действие.
    private async Task<PinResult> AllowAsync(PinAction action, string pin, Func<int, IpcMessage> act)
    {
        if (_client is null)
            return new(PinOutcome.Unavailable);
        var result = await _pin.AskAsync(id => new Allow(id, action, pin));
        if (result.Outcome != PinOutcome.Ok)
            return result;
        var done = await ActAsync(act, LongTimeout);
        return done.Success ? result : new(done.Error == GuardProblem.StalePin ? PinOutcome.Expired : PinOutcome.Unavailable);
    }

    private void FailPending()
    {
        foreach (var id in _pending.Keys)
        {
            if (_pending.TryRemove(id, out var waiter))
                waiter.TrySetResult(new GuardActionResult(false, Loc.T("Error_NoConnection")));
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _pin.Dispose();
    }
}
