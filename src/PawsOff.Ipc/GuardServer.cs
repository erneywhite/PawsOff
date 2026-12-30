using System.IO.Pipes;
using System.Threading.Channels;
using PawsOff.Core;

namespace PawsOff.Ipc;

/// <summary>
/// Сторона стража. Служба подключается одна; пока её нет, охрана работает сама, а новости копятся.
/// Снять охрану служба может, только если человек ввёл на это PIN в канал <see cref="PinServer"/>.
/// </summary>
public sealed class GuardServer(IVaultGuard guard, AccessGate access, IClientVerifier verifier, string pipeName = GuardServer.PipeName,
    Action<string>? log = null, TimeProvider? time = null)
{
    public const string PipeName = "PawsOff.guard.v1";
    private const int MostMissed = 500, QueueLimit = 8192;

    private sealed class Client(NamedPipeServerStream pipe)
    {
        public readonly NamedPipeServerStream Pipe = pipe;
        public readonly Channel<IpcMessage> Queue = Channel.CreateBounded<IpcMessage>(QueueLimit);
    }

    // Порядок блокировок: охрана, _stateGate, PIN, _gate.
    private readonly Lock _stateGate = new();
    private readonly Lock _gate = new();
    private readonly List<IpcMessage> _missed = [];
    private readonly Dictionary<ProcessKey, GuardDenied> _frozen = [];
    private Client? _client;
    private volatile bool _paused;
    private volatile IReadOnlyList<ProcessKey> _windows = [];

    /// <summary>Дольше пауза не бывает: о ней могли забыть.</summary>
    public static readonly TimeSpan LongestPause = TimeSpan.FromHours(12);
    /// <summary>Столько пауза живёт без службы: вернуть охрану было бы некому.</summary>
    public static readonly TimeSpan PauseAlone = TimeSpan.FromMinutes(3);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _pauseGate = new();
    private long _pausedAt, _aloneSince = (time ?? TimeProvider.System).GetTimestamp();

    // Перенос и возврат папки идут секунды. Решения по замороженным и пауза их не ждут.
    private readonly Channel<Action> _work = Channel.CreateUnbounded<Action>(new() { SingleReader = true });
    private PipeAddress? _address;

    /// <summary>Имя канала занял кто-то другой.</summary>
    public event Action<ProcessKey>? Taken;

    /// <summary>Самозащите тоже надо знать о паузе.</summary>
    public event Action<bool>? PausedChanged;

    /// <summary>Служба просила открыть доступ, на который человек PIN не вводил. Исправная служба так не делает.</summary>
    public event Action? Forged;

    /// <summary>Файлы программы сейчас меняет установщик.</summary>
    public bool Updating
    {
        get => _updating;
        set
        {
            _updating = value;
            SendState();
        }
    }

    private volatile bool _updating;

    public bool OwnsWindow(int pid) => ProcessClock.Of(pid) is { } start && _windows.Contains(new(pid, start));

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
        guard.DecoysChanged += _ => SendState();
        guard.ProgramChanged += state =>
        {
            SendState();
            lock (_gate)
                Tell(new ProgramChanged(state), keep: false);
        };
        access.Happened += kind =>
        {
            if (kind is not (SelfEventKind.PinSet or SelfEventKind.PinChanged or SelfEventKind.KeyChanged))
                Note(kind);
            else
                // Сначала новое состояние: по записи служба решает, включать ли самозащиту. Здесь PIN ещё под блокировкой.
                Background.Start(() =>
                {
                    SendState();
                    Note(kind);
                }, m => log?.Invoke(m));
        };
    }

    /// <summary>Запись о самом стороже: журнал ведёт служба.</summary>
    public void Note(SelfEventKind kind, int? pid = null, DateTimeOffset since = default, string? exe = null)
    {
        lock (_gate)
            Tell(new GuardNote(kind, pid, since) { Exe = exe }, keep: true);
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
        var working = Task.Run(WorkAsync, CancellationToken.None);
        using var watch = new Timer(_ => Background.Run(CheckPause, m => log?.Invoke(m)), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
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
            _work.Writer.TryComplete();
            await working.ConfigureAwait(false);
        }
    }

    private async Task WorkAsync()
    {
        await foreach (var act in _work.Reader.ReadAllAsync().ConfigureAwait(false))
            Background.Run(act, m => log?.Invoke(m));
    }

    private void Later(Client client, int id, Func<GuardActionResult> act) => _work.Writer.TryWrite(() =>
    {
        var result = Refused;
        Background.Run(() => result = act(), m => log?.Invoke(m));
        Done(client, id, result);
    });

    /// <summary>Не пора ли вернуть охрану.</summary>
    public void CheckPause()
    {
        bool alone;
        lock (_gate)
            alone = _client is null;
        if (_paused && _time.GetElapsedTime(_pausedAt) >= LongestPause)
            EndPause("пауза слишком долгая");
        else if (_paused && alone && _time.GetElapsedTime(_aloneSince) >= PauseAlone && _time.GetElapsedTime(_pausedAt) >= PauseAlone)
            EndPause("пауза без службы");
    }

    public void EndPause(string why)
    {
        if (!_paused)
            return;
        log?.Invoke(why + ", включаю охрану");
        SetPaused(false);
        SendState();
    }

    private void SetPaused(bool paused)
    {
        lock (_pauseGate)
        {
            if (_paused == paused)
                return;
            _pausedAt = _time.GetTimestamp();
            _paused = paused;
            guard.SetPaused(paused);
            PausedChanged?.Invoke(paused);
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
                    _aloneSince = _time.GetTimestamp();
                    _windows = [];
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
                Later(client, add.RequestId, () => guard.Add(add.Request));
                break;
            case GuardRemove remove:
                Consented(client, remove.RequestId, PinAction.Skip(remove.Ids), () => guard.RemoveAll(remove.Ids));
                break;
            case GuardTrust trust:
                Consented(client, trust.RequestId, PinAction.Trust(trust.Id, trust.Hashes), () => guard.Trust(trust.Id, trust.Hashes));
                break;
            case GuardClear clear:
                Consented(client, clear.RequestId, PinAction.Clear(clear.Id), () => guard.Clear(clear.Id));
                break;
            case GuardPause pause:
                // Включить охрану можно и без PIN.
                var refused = !pause.Paused || _paused ? null : Refusal(PinAction.Pause);
                if (refused is null)
                    SetPaused(pause.Paused);
                Done(client, pause.RequestId, refused ?? GuardActionResult.Ok);
                break;
            case GuardDecoys decoys when decoys.On:
                Later(client, decoys.RequestId, () => guard.SetDecoys(true));
                break;
            case GuardDecoys decoys:
                Consented(client, decoys.RequestId, PinAction.Decoys, () => guard.SetDecoys(false));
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
            case GuardAccuse accuse:
                // Подпись чужого файла читается сколько угодно, остальные просьбы её не ждут.
                Background.Start(() => Done(client, accuse.RequestId, guard.Accuse(new(accuse.Pid, accuse.StartTime), accuse.Reason)), m => log?.Invoke(m));
                break;
            case GuardAllowed ask:
                Done(client, ask.RequestId, access.IsAllowed(ask.Action) ? GuardActionResult.Ok : Refused);
                break;
            case GuardWindows windows:
                _windows = windows.Windows;
                Done(client, windows.RequestId, GuardActionResult.Ok);
                break;
            case GuardPing ping:
                Done(client, ping.RequestId, guard.Answers ? GuardActionResult.Ok : Refused);
                break;
            default:
                throw new IpcProtocolException(ErrorCode.BadMessage, "Такое сообщение страж не принимает.");
        }
    }

    private static readonly GuardActionResult Refused = new(false, GuardProblem.Unknown);

    // Согласие тратим сразу, а не когда дойдёт очередь: ждать она может дольше, чем оно живёт.
    private void Consented(Client client, int id, PinAction action, Func<GuardActionResult> act)
    {
        if (Refusal(action) is { } refused)
            Done(client, id, refused);
        else
            Later(client, id, act);
    }

    private GuardActionResult? Refusal(PinAction action)
    {
        switch (access.Spend(action))
        {
            case Consent.Given:
                return null;
            case Consent.Stale:
                log?.Invoke($"{action.Kind} {string.Join(", ", action.Ids)}: PIN вводили слишком давно, отказано");
                return new(false, GuardProblem.StalePin);
        }

        log?.Invoke($"ТРЕВОГА: служба просит {action.Kind} {string.Join(", ", action.Ids)}, а PIN на это не вводили. Отказано");
        Note(SelfEventKind.Forged);
        Forged?.Invoke();
        return Refused;
    }

    private void Done(Client client, int id, GuardActionResult result)
    {
        SendState();
        client.Queue.Writer.TryWrite(new DecisionResult(id, result.Success, result.Error));
    }

    private GuardState State() => new(guard.Programs, guard.Vaults.All, guard.Settings, access.State, _paused, guard.Frozen, guard.Decoys) { Updating = _updating };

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

    private NamedPipeServerStream Create(bool first) => (_address ??= new(pipeName, PipeSquatter.Report(o => Taken?.Invoke(o), log))).Open(first, (name, alone) => NamedPipeServerStreamAcl.Create(
        name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | (alone ? PipeOptions.FirstPipeInstance : PipeOptions.None), 4096, 4096, PipeAcl.CreateForSystem()));
}
