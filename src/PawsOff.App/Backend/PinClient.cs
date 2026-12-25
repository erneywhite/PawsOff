using System.Collections.Concurrent;
using System.IO;
using PawsOff.App.Views;
using PawsOff.Core;
using PawsOff.Ipc;

namespace PawsOff.App.Backend;

/// <summary>Прямая связь со стражем: PIN, ключ и всё о сейфе идут только сюда, мимо службы.</summary>
public sealed class PinClient(string pipeName, bool requireSystemServer) : ISafeClient, IDisposable
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1), AnswerTimeout = TimeSpan.FromSeconds(15),
        // Права на папку старого сейфа расставляются по одному файлу.
        LongTimeout = TimeSpan.FromMinutes(10);
    private static readonly string GuardPath = Path.Combine(AppContext.BaseDirectory, "Guard", "PawsOff.Guard.exe");

    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<IpcMessage?>> _asked = new();
    private volatile PipeClient? _client;
    private int _lastId;

    public event Action<AccessState>? AccessChanged;

    /// <summary>Служба просила снять охрану без PIN.</summary>
    public event Action? Alarmed;

    public event Action<SafeInfo?>? Changed;
    public event Action<SafeKnock>? Knocked;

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
                await client.SendAsync(new SafeLanguage(Loc.IsWindowsRussian), ct);
                while (await client.ReadAsync(ct) is { } message)
                {
                    switch (message)
                    {
                        case GuardAlarm:
                            Alarmed?.Invoke();
                            break;
                        case PinAnswer answer:
                            AccessChanged?.Invoke(answer.Access);
                            Answer(answer.RequestId, answer);
                            break;
                        case SafeAnswer answer:
                            Answer(answer.RequestId, answer);
                            break;
                        case SafeNow now:
                            Changed?.Invoke(now.Safe);
                            break;
                        case MarkNow now:
                            // У окна без полных прав метку прочитает любая программа, и подделке она станет известна.
                            if (!requireSystemServer || Environment.IsPrivilegedProcess)
                                PinMarkLine.Set(now.Mark);
                            break;
                        case SafeKnocked knocked:
                            Knocked?.Invoke(knocked.Knock);
                            break;
                    }
                }
            }
            catch (Exception)
            {
                // Стража нет или он перезапускается: пробуем снова.
            }

            if (_client is not null)
                Changed?.Invoke(null);
            _client = null;
            PinMarkLine.Set(null);
            foreach (var id in _asked.Keys)
                Answer(id, null);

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

    private void Answer(int id, IpcMessage? message)
    {
        if (_asked.TryRemove(id, out var waiting))
            waiting.TrySetResult(message);
    }

    public async Task<PinResult> AskAsync(Func<int, IpcMessage> message) =>
        await SendAsync(message, AnswerTimeout) is PinAnswer answer ? answer.Result : new(PinOutcome.Unavailable);

    private async Task<SafeResult> AskSafeAsync(Func<int, IpcMessage> message, TimeSpan? limit = null) =>
        await SendAsync(message, limit ?? AnswerTimeout) is SafeAnswer answer ? new(answer.Pin, answer.Problem) : SafeResult.Unavailable;

    public Task<SafeResult> CreateAsync(string pin, string key, string place, string view, bool old) =>
        AskSafeAsync(id => new CreateSafe(id, pin, key, place, view, old), LongTimeout);
    public Task<SafeResult> OpenAsync(string pin, int? minutes) => AskSafeAsync(id => new OpenSafe(id, pin, minutes));
    public Task<SafeResult> ExtendAsync(int minutes) => AskSafeAsync(id => new ExtendSafe(id, minutes));
    public Task<SafeResult> CloseAsync() => AskSafeAsync(id => new CloseSafe(id));
    public Task<SafeResult> CheckAsync(bool on) => AskSafeAsync(id => new CheckSafe(id, on));
    public Task<SafeResult> AllowAsync(string pin, string exe) => AskSafeAsync(id => new AllowInSafe(id, pin, exe));
    public Task<SafeResult> ForbidAsync(string exe) => AskSafeAsync(id => new ForbidInSafe(id, exe));
    public Task<SafeResult> ForgetAsync(string pin, string key) => AskSafeAsync(id => new ForgetSafe(id, pin, key), LongTimeout);

    public Task<SafeResult> RemoveEmptyAsync() => AskSafeAsync(id => new RemoveEmptySafe(id), LongTimeout);

    /// <returns>null, если ответа нет.</returns>
    private async Task<IpcMessage?> SendAsync(Func<int, IpcMessage> message, TimeSpan limit)
    {
        if (_client is not { } client)
            return null;
        var id = Interlocked.Increment(ref _lastId);
        var waiting = new TaskCompletionSource<IpcMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _asked[id] = waiting;
        try
        {
            await client.SendAsync(message(id), _stop.Token);
            return await waiting.Task.WaitAsync(limit, _stop.Token);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            return null;
        }
        finally
        {
            _asked.TryRemove(id, out _);
        }
    }

    public void Dispose() => _stop.Cancel();
}
