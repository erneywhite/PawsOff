using System.IO.Pipes;
using System.Threading.Channels;
using PawsOff.Core;

namespace PawsOff.Ipc;

/// <summary>
/// Сторона стража. Служба подключается одна; пока её нет, охрана работает сама, а новости копятся.
/// PIN проверяет страж: взломанная служба не снимет охрану без верного PIN.
/// </summary>
public sealed class GuardServer(IVaultGuard guard, AccessGate access, IClientVerifier verifier, string pipeName = GuardServer.PipeName,
    Action<string>? log = null, TimeProvider? time = null)
{
    public const string PipeName = "PawsOff.guard.v1";
    private const int MostMissed = 500, QueueLimit = 8192;

    /// <summary>Столько после верного PIN служба может снять охрану: «Не сторожить» отмечают сразу у нескольких программ.</summary>
    public static readonly TimeSpan PinHolds = TimeSpan.FromSeconds(30);

    private sealed class Client(NamedPipeServerStream pipe)
    {
        public readonly NamedPipeServerStream Pipe = pipe;
        public readonly Channel<IpcMessage> Queue = Channel.CreateBounded<IpcMessage>(QueueLimit);
        public DateTimeOffset UnlockedUntil = DateTimeOffset.MinValue;
    }

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    // Порядок блокировок: охрана, _stateGate, PIN, _gate.
    private readonly Lock _stateGate = new();
    private readonly Lock _gate = new();
    private readonly List<IpcMessage> _missed = [];
    private readonly Dictionary<ProcessKey, GuardDenied> _frozen = [];
    private Client? _client;
    private volatile bool _paused;

    /// <summary>Самозащите тоже надо знать о паузе.</summary>
    public event Action<bool>? PausedChanged;

    /// <summary>До запуска охраны: иначе первые отказы потерялись бы.</summary>
    public void Listen()
    {
        guard.Denied += attempt =>
        {
            var message = new GuardDenied(attempt);
            lock (_gate)
            {
                if (attempt.Frozen)
                    _frozen.TryAdd(attempt.Process.Key, message);
                Tell(message, keep: true);
            }
        };
        guard.ProcessExited += key =>
        {
            lock (_gate)
            {
                _frozen.Remove(key);
                Tell(new GuardExited(key.Pid, key.StartTime), keep: true);
            }
        };
        guard.ProgramChanged += state =>
        {
            SendState();
            lock (_gate)
                Tell(new ProgramChanged(state), keep: false);
        };
        access.Happened += kind => Note(kind);
    }

    /// <summary>Запись о самом стороже: журнал ведёт служба.</summary>
    public void Note(SelfEventKind kind, int? pid = null)
    {
        lock (_gate)
            Tell(new GuardNote(kind, pid), keep: true);
    }

    /// <summary>Аварийный выход: сказать службе и дать ей время остановиться.</summary>
    public async Task EndAsync()
    {
        lock (_gate)
            Tell(new GuardEnded(), keep: false);
        for (var i = 0; i < 50; i++)
        {
            lock (_gate)
            {
                if (_client is null)
                    return;
            }

            await Task.Delay(100).ConfigureAwait(false);
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        NamedPipeServerStream? listener = null;
        var served = new List<Task>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    listener ??= Create(first: served.All(t => t.IsCompleted));
                    await listener.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    var connected = listener;
                    listener = null;
                    // Следующий экземпляр до обслуживания, чтобы имя канала не освобождалось.
                    listener = Create(first: false);
                    served.RemoveAll(t => t.IsCompleted);
                    served.Add(ServeAsync(connected, ct));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    log?.Invoke($"канал стража: {ex.Message}");
                    listener?.Dispose();
                    listener = null;
                    await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            listener?.Dispose();
            await Task.WhenAll(served).ConfigureAwait(false);
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var client = new Client(pipe);
        Task? writer = null;
        try
        {
            if (!verifier.Verify(pipe))
            {
                log?.Invoke("к стражу подключалась не служба, отказано");
                return;
            }

            using (var hello = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                hello.CancelAfter(TimeSpan.FromSeconds(5));
                if (await Protocol.ReadAsync(pipe, Protocol.MaxRequestBytes, hello.Token).ConfigureAwait(false) is not Hello)
                    return;
            }

            client.Queue.Writer.TryWrite(new Welcome());
            lock (_stateGate)
            {
                var state = State();
                lock (_gate)
                {
                    // Прежняя служба могла упасть, а её конец канала ещё не закрылся.
                    _client?.Pipe.Dispose();
                    _client = client;
                    client.Queue.Writer.TryWrite(state);
                    // Замороженные ждут решения человека и после перезапуска службы.
                    foreach (var message in _frozen.Values.Except(_missed).Concat(_missed))
                        client.Queue.Writer.TryWrite(message);
                    _missed.Clear();
                }
            }

            log?.Invoke("служба подключилась");
            writer = PumpAsync(client, stop.Token);
            while (await Protocol.ReadAsync(pipe, Protocol.MaxRequestBytes, stop.Token).ConfigureAwait(false) is { } message)
                Handle(client, message, stop.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            log?.Invoke("канал стража: " + ex);
        }
        finally
        {
            lock (_gate)
            {
                if (_client == client)
                {
                    _client = null;
                    log?.Invoke("служба отключилась, охрана работает без неё");
                }
            }

            client.Queue.Writer.TryComplete();
            stop.CancelAfter(TimeSpan.FromSeconds(1));
            if (writer is not null)
                await writer.ConfigureAwait(false);
            await pipe.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void Handle(Client client, IpcMessage message, CancellationToken ct)
    {
        switch (message)
        {
            case GuardAdd add:
                Done(client, add.RequestId, guard.Add(add.Request));
                break;
            case GuardRemove remove:
                Done(client, remove.RequestId, Unlocked(client, "не сторожить " + remove.Id) ? guard.Remove(remove.Id) : Refused);
                break;
            case GuardTrust trust:
                Done(client, trust.RequestId, Unlocked(client, "признать плагины " + trust.Id) ? guard.Trust(trust.Id, trust.Hashes) : Refused);
                break;
            case GuardPause pause:
                // Включить охрану можно и без PIN.
                var allowed = !pause.Paused || Unlocked(client, "пауза");
                if (allowed && _paused != pause.Paused)
                {
                    _paused = pause.Paused;
                    guard.SetPaused(pause.Paused);
                    PausedChanged?.Invoke(pause.Paused);
                }

                Done(client, pause.RequestId, allowed ? GuardActionResult.Ok : Refused);
                break;
            case GuardApply apply:
                // Завершение программы занимает секунды, остальные просьбы его не ждут.
                _ = Task.Run(async () =>
                {
                    var key = new ProcessKey(apply.Pid, apply.StartTime);
                    GuardActionResult result;
                    try
                    {
                        result = await guard.ApplyAsync(key, apply.Decision, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        log?.Invoke($"решение по {apply.Pid}: {ex}");
                        result = Refused;
                    }

                    if (result.Success && apply.Decision != UserDecision.KeepFrozen)
                    {
                        lock (_gate)
                            _frozen.Remove(key);
                    }

                    Done(client, apply.RequestId, result);
                }, CancellationToken.None);
                break;
            case CheckPin check:
                var checkedPin = access.Check(check.Pin);
                if (checkedPin.Outcome == PinOutcome.Ok)
                    client.UnlockedUntil = _time.GetUtcNow() + PinHolds;
                Answer(client, check.RequestId, checkedPin);
                break;
            case SetPin set:
                Answer(client, set.RequestId, access.SetPin(set.OldPin, set.NewPin));
                break;
            case NewRecoveryKey create:
                Answer(client, create.RequestId, access.NewRecoveryKey(create.Pin));
                break;
            case ConfirmRecoveryKey confirm:
                Answer(client, confirm.RequestId, access.ConfirmRecoveryKey(confirm.Key));
                break;
            default:
                throw new IpcProtocolException(ErrorCode.BadMessage, "Такое сообщение страж не принимает.");
        }
    }

    private static readonly GuardActionResult Refused = new(false, GuardProblem.Unknown);

    private bool Unlocked(Client client, string what)
    {
        if (_time.GetUtcNow() < client.UnlockedUntil)
            return true;
        log?.Invoke($"{what}: без верного PIN отказано");
        return false;
    }

    private void Done(Client client, int id, GuardActionResult result)
    {
        SendState();
        client.Queue.Writer.TryWrite(new DecisionResult(id, result.Success, result.Error));
    }

    private void Answer(Client client, int id, PinResult result)
    {
        SendState();
        client.Queue.Writer.TryWrite(new PinAnswer(id, result, access.State));
    }

    private GuardState State() => new(guard.Programs, guard.Vaults.All, guard.Settings, access.State, _paused);

    private void SendState()
    {
        // Снимок и отправка вместе: иначе старый обогнал бы новый.
        lock (_stateGate)
        {
            var state = State();
            lock (_gate)
                Tell(state, keep: false);
        }
    }

    // Под _gate.
    private void Tell(IpcMessage message, bool keep)
    {
        if (_client is { } client)
        {
            // Служба перестала читать: пусть подключится заново.
            if (!client.Queue.Writer.TryWrite(message))
                client.Pipe.Dispose();
            return;
        }

        if (!keep)
            return;
        if (_missed.Count >= MostMissed)
            _missed.RemoveAt(0);
        _missed.Add(message);
    }

    private async Task PumpAsync(Client client, CancellationToken ct)
    {
        try
        {
            await foreach (var message in client.Queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await Protocol.WriteAsync(client.Pipe, message, Protocol.MaxResponseBytes, ct).ConfigureAwait(false);
                }
                catch (IpcProtocolException ex)
                {
                    log?.Invoke("сообщение службе не отправлено: " + ex.Message);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private NamedPipeServerStream Create(bool first) => NamedPipeServerStreamAcl.Create(
        pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None), 4096, 4096, PipeAcl.CreateForSystem());
}
