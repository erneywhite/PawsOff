using System.Collections.Concurrent;
using System.IO;
using PawsOff.Core;
using PawsOff.Ipc;

namespace PawsOff.App.Backend;

/// <summary>Прямая связь со стражем: PIN и ключ идут только сюда, мимо службы.</summary>
public sealed class PinClient(string pipeName, bool requireSystemServer) : IDisposable
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1), AnswerTimeout = TimeSpan.FromSeconds(15);
    private static readonly string GuardPath = Path.Combine(AppContext.BaseDirectory, "Guard", "PawsOff.Guard.exe");

    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<PinResult>> _asked = new();
    private volatile PipeClient? _client;
    private int _lastId;

    public event Action<AccessState>? AccessChanged;

    /// <summary>Служба просила снять охрану без PIN.</summary>
    public event Action? Alarmed;

    public void Start() => _ = Task.Run(RunAsync);

    private async Task RunAsync()
    {
        var ct = _stop.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var client = await PipeClient.ConnectAsync(pipeName, requireSystemServer, ct: ct);
                // Канал с этим именем могла занять и взломанная служба: она тоже SYSTEM. Без прав администратора путь могут и не сказать,
                // а с ними отказ сам по себе подозрителен.
                var server = requireSystemServer ? ExePathClientVerifier.TryGetImagePath(client.ServerPid) : null;
                if (requireSystemServer && (server is not null || Environment.IsPrivilegedProcess)
                    && !GuardPath.Equals(server, StringComparison.OrdinalIgnoreCase))
                    throw new UnauthorizedAccessException("канал PIN открыл не страж");
                _client = client;
                while (await client.ReadAsync(ct) is { } message)
                {
                    if (message is GuardAlarm)
                    {
                        Alarmed?.Invoke();
                    }
                    else if (message is PinAnswer answer)
                    {
                        AccessChanged?.Invoke(answer.Access);
                        if (_asked.TryRemove(answer.RequestId, out var waiting))
                            waiting.TrySetResult(answer.Result);
                    }
                }
            }
            catch (Exception)
            {
                // Стража нет или он перезапускается: пробуем снова.
            }

            _client = null;
            foreach (var id in _asked.Keys)
            {
                if (_asked.TryRemove(id, out var waiting))
                    waiting.TrySetResult(new(PinOutcome.Unavailable));
            }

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

    public async Task<PinResult> AskAsync(Func<int, IpcMessage> message)
    {
        if (_client is not { } client)
            return new(PinOutcome.Unavailable);
        var id = Interlocked.Increment(ref _lastId);
        var waiting = new TaskCompletionSource<PinResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _asked[id] = waiting;
        try
        {
            await client.SendAsync(message(id), _stop.Token);
            return await waiting.Task.WaitAsync(AnswerTimeout, _stop.Token);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            return new(PinOutcome.Unavailable);
        }
        finally
        {
            _asked.TryRemove(id, out _);
        }
    }

    public void Dispose() => _stop.Cancel();
}
