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
    private volatile PipeClient? _client;
    private int _requestId;

    public event Action<bool>? ConnectionChanged;
    public event Action<IReadOnlyList<ProtectedProgramState>, GuardSettings>? SnapshotStarted;
    public event Action<DenialEvent>? EventChanged;
    public event Action<ProtectedProgramState>? ProgramChanged;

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
                break;
            case EventChanged e:
                EventChanged?.Invoke(e.Event);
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

    public async Task<GuardActionResult> DecideAsync(Guid eventId, UserDecision decision)
    {
        if (_client is not { } client)
            return new(false, Loc.T("Error_NoConnection"));

        var id = Interlocked.Increment(ref _requestId);
        var waiter = new TaskCompletionSource<GuardActionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = waiter;
        try
        {
            await client.SendAsync(new Decide(id, eventId, decision), _stop.Token);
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

    private void FailPending()
    {
        foreach (var id in _pending.Keys)
        {
            if (_pending.TryRemove(id, out var waiter))
                waiter.TrySetResult(new GuardActionResult(false, Loc.T("Error_NoConnection")));
        }
    }

    public void Dispose() => _stop.Cancel();
}
