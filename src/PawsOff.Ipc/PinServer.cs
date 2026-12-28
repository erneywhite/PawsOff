using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Threading.Channels;
using PawsOff.Core;

namespace PawsOff.Ipc;

/// <summary>
/// Сторона стража для окна. PIN и ключ идут сюда напрямую, служба их не видит. Верный PIN разрешает ровно то,
/// что человек видел в окне, и один раз: само действие потом выполняет служба.
/// </summary>
public sealed class PinServer(AccessGate access, IClientVerifier verifier, string pipeName = PinServer.PipeName, Action<string>? log = null, ISafe? safe = null,
    IClientVerifier? setup = null, Func<IReadOnlyList<OpenProgram>>? open = null)
{
    public const string PipeName = "PawsOff.pin.v1";
    private const int MaxClients = 8, MostItems = 200;

    /// <summary>Канал для службы, запущенной в консоли: стража там нет.</summary>
    public static string NameFor(string servicePipe) => servicePipe == PipeNames.Default ? PipeName : servicePipe + ".pin";

    // Окно и SID того, кто его открыл.
    private readonly ConcurrentDictionary<Channel<IpcMessage>, string?> _clients = new();
    private int _alarmWaits;
    private PipeAddress? _address;

    /// <summary>
    /// true: PIN введён, установщик сейчас заменит файлы, самозащиту снять. false: он пропал, вернуть.
    /// Ответ уходит, только когда обработчик закончил.
    /// </summary>
    public event Action<bool>? Updating;

    /// <summary>Прошлый страж уже получил PIN на обновление, а нас из-за него и запустили.</summary>
    public bool IsUpdating
    {
        get => _isUpdating;
        set => _isUpdating = value;
    }

    private volatile bool _isUpdating;

    /// <summary>Программу удаляют: снять охрану насовсем и вернуть папки. Возвращает, что не вышло.</summary>
    public Func<IReadOnlyList<RecoveryProblem>>? Lift { get; init; }

    public IQuarantine? Quarantine { get; init; }

    private void SetUpdating(bool on)
    {
        _isUpdating = on;
        Updating?.Invoke(on);
    }

    /// <summary>Имя канала занял кто-то другой.</summary>
    public event Action<ProcessKey>? Taken;

    /// <summary>Служба просила открыть доступ без согласия человека. Окну говорим сами: взломанная служба промолчала бы.</summary>
    public void Alarm()
    {
        var told = false;
        foreach (var queue in _clients.Keys)
            told |= queue.Writer.TryWrite(new GuardAlarm());
        // Окна нет: скажем первому, которое откроется.
        if (!told)
            Volatile.Write(ref _alarmWaits, 1);
    }

    private void Tell(IpcMessage message)
    {
        foreach (var queue in _clients.Keys)
            queue.Writer.TryWrite(message);
    }

    private void TellAlarm(Channel<IpcMessage> queue)
    {
        if (Interlocked.Exchange(ref _alarmWaits, 0) == 1 && !queue.Writer.TryWrite(new GuardAlarm()))
            Volatile.Write(ref _alarmWaits, 1);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        NamedPipeServerStream? listener = null;
        var served = new List<Task>();
        void OnSafe(SafeInfo info) => Tell(new SafeNow(info));
        void OnKnock(SafeKnock knock) => Tell(new SafeKnocked(knock));
        if (safe is not null)
        {
            safe.Changed += OnSafe;
            safe.Knocked += OnKnock;
        }

        void OnQuarantine()
        {
            foreach (var (queue, sid) in _clients)
                queue.Writer.TryWrite(new QuarantineNow(Quarantine!.FilesOf(sid)));
        }

        if (Quarantine is not null)
            Quarantine.Changed += OnQuarantine;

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
                    log?.Invoke($"канал PIN: {ex.Message}");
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
            if (safe is not null)
            {
                safe.Changed -= OnSafe;
                safe.Knocked -= OnKnock;
            }

            if (Quarantine is not null)
                Quarantine.Changed -= OnQuarantine;
            listener?.Dispose();
            await Task.WhenAll(served).ConfigureAwait(false);
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var queue = Channel.CreateBounded<IpcMessage>(64);
        Task? writer = null;
        try
        {
            var ours = verifier.Verify(pipe);
            if (!ours && setup?.Verify(pipe) == true)
            {
                await ServeSetupAsync(pipe, ct).ConfigureAwait(false);
                return;
            }

            if (_clients.Count >= MaxClients || !ours)
            {
                log?.Invoke("к каналу PIN подключалось не наше окно, отказано");
                return;
            }

            using (var hello = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                hello.CancelAfter(TimeSpan.FromSeconds(5));
                if (await Protocol.ReadAsync(pipe, Protocol.MaxRequestBytes, hello.Token).ConfigureAwait(false) is not Hello)
                    return;
            }

            queue.Writer.TryWrite(new Welcome());
            writer = PumpAsync(pipe, queue.Reader, stop.Token);
            var person = ClientUser.Sid(pipe);
            _clients[queue] = person;
            TellAlarm(queue);
            if (safe is not null)
                queue.Writer.TryWrite(new SafeNow(safe.Info));
            if (Quarantine is not null)
                queue.Writer.TryWrite(new QuarantineNow(Quarantine.FilesOf(person)));
            if (access.Mark is { } mark)
                queue.Writer.TryWrite(new MarkNow(mark));
            var faces = new HelloSession(access, person);
            queue.Writer.TryWrite(new HelloNow(faces.IsOn));
            while (await Protocol.ReadAsync(pipe, Protocol.MaxRequestBytes, stop.Token).ConfigureAwait(false) is { } message)
            {
                if (message is SafeLanguage language)
                {
                    if (ClientUser.Sid(pipe) is { } sid)
                        safe?.Speak(sid, language.Russian);
                    continue;
                }

                if (message is AskHello ask)
                {
                    if (!queue.Writer.TryWrite(new HelloNonce(ask.RequestId, faces.NewNonce())))
                        return;
                    continue;
                }

                var confirmed = message is IConfirmed request ? faces.Check(request) : null;
                if (confirmed is not null)
                    log?.Invoke($"Windows Hello, {message.GetType().Name}: {confirmed.Outcome}");
                if (confirmed is { Outcome: PinOutcome.HelloGone })
                    queue.Writer.TryWrite(new HelloNow(false));

                if (safe is not null && Safe(pipe, message, confirmed) is { } answer)
                {
                    log?.Invoke($"сейф, {message.GetType().Name}: {answer.Pin.Outcome} {answer.Problem}");
                    if (!queue.Writer.TryWrite(answer))
                        return;
                    continue;
                }

                if (Quarantine is not null && Quarantined(pipe, message, confirmed) is { } told)
                {
                    log?.Invoke($"карантин, {message.GetType().Name}: {told.Pin.Outcome} {told.Outcome?.Problem}");
                    if (!queue.Writer.TryWrite(told))
                        return;
                    continue;
                }

                var (id, what, result) = message switch
                {
                    SetPin set => (set.RequestId, "смена PIN", access.SetPin(set.OldPin, set.NewPin)),
                    NewRecoveryKey create => (create.RequestId, "новый ключ восстановления", access.NewRecoveryKey(create.Pin, confirmed)),
                    ConfirmRecoveryKey confirm => (confirm.RequestId, "проверка нового ключа восстановления", access.ConfirmRecoveryKey(confirm.Key)),
                    Allow allow when allow.Action.Ids.Count <= MostItems && allow.Action.Hashes.Count <= MostItems =>
                        (allow.RequestId, $"PIN на {allow.Action.Kind} {string.Join(", ", allow.Action.Ids)}", access.Allow(allow.Action, allow.Pin, confirmed)),
                    StartHello start => (start.RequestId, "PIN на Windows Hello", faces.Start(start.Pin)),
                    SetHello set => (set.RequestId, set.Key is null ? "Windows Hello выключить" : "Windows Hello включить", faces.Set(set.Key)),
                    _ => throw new IpcProtocolException(ErrorCode.BadMessage, "Такое сообщение канал PIN не принимает."),
                };
                log?.Invoke($"{what}: {result.Outcome}");
                if (message is SetHello)
                    queue.Writer.TryWrite(new HelloNow(faces.IsOn));
                if (!queue.Writer.TryWrite(new PinAnswer(id, result, access.State)))
                    return;
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            log?.Invoke("канал PIN: " + ex);
        }
        finally
        {
            _clients.TryRemove(queue, out _);
            queue.Writer.TryComplete();
            stop.CancelAfter(TimeSpan.FromSeconds(1));
            if (writer is not null)
                await writer.ConfigureAwait(false);
            await pipe.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Windows Hello для одного подключения: одноразовые данные живут здесь же.</summary>
    private sealed class HelloSession(AccessGate access, string? sid)
    {
        private static readonly TimeSpan StartHolds = TimeSpan.FromMinutes(5);
        private byte[]? _nonce;
        private long _asked;
        private long? _started;

        public bool IsOn => sid is not null && access.HasHello(sid);

        public byte[] NewNonce()
        {
            _asked = TimeProvider.System.GetTimestamp();
            return _nonce = RandomNumberGenerator.GetBytes(HelloProof.NonceSize);
        }

        /// <returns>null, если подтверждают PIN.</returns>
        public PinResult? Check(IConfirmed request)
        {
            if (HelloProof.Read(request.Pin) is not { } signature)
                return null;
            var nonce = _nonce;
            _nonce = null;
            if (sid is null || !access.HasHello(sid))
                return new(PinOutcome.HelloGone);
            if (nonce is null || TimeProvider.System.GetElapsedTime(_asked) > HelloProof.Holds)
                return new(PinOutcome.HelloRefused);
            if (access.CheckHello(sid, HelloProof.Data(nonce, request), signature))
                return Fine;
            // Ключ с нашим именем в Windows уже не тот: после сброса Hello или кто-то его заменил. Дальше только PIN.
            access.SetHello(sid, null);
            return new(PinOutcome.HelloGone);
        }

        public PinResult Start(string pin)
        {
            var result = access.Check(pin);
            _started = result.Outcome == PinOutcome.Ok ? TimeProvider.System.GetTimestamp() : null;
            return result;
        }

        public PinResult Set(byte[]? key)
        {
            var may = _started is { } at && TimeProvider.System.GetElapsedTime(at) < StartHolds;
            _started = null;
            if (sid is null || key is not null && !may)
                return new(PinOutcome.Unavailable);
            return access.SetHello(sid, key) ? Fine : new(PinOutcome.Unavailable);
        }
    }

    private readonly SemaphoreSlim _setups = new(1, 1);

    private async Task ServeSetupAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        if (!await _setups.WaitAsync(0, ct).ConfigureAwait(false))
            return;
        var allowed = _isUpdating;
        var mayLift = false;
        try
        {
            using (var hello = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                hello.CancelAfter(TimeSpan.FromSeconds(5));
                if (await Protocol.ReadAsync(pipe, Protocol.MaxRequestBytes, hello.Token).ConfigureAwait(false) is not Hello)
                    return;
            }

            log?.Invoke("установщик на связи");
            await Protocol.WriteAsync(pipe, new Welcome(), Protocol.MaxResponseBytes, ct).ConfigureAwait(false);
            if (access.Mark is { } mark)
                await Protocol.WriteAsync(pipe, new MarkNow(mark), Protocol.MaxResponseBytes, ct).ConfigureAwait(false);
            while (await Protocol.ReadAsync(pipe, Protocol.MaxRequestBytes, ct).ConfigureAwait(false) is { } message)
            {
                IpcMessage answer;
                switch (message)
                {
                    case AskUpdate ask:
                        answer = new UpdateInfo(ask.RequestId, access.State.HasRecoveryKey, open?.Invoke() ?? [],
                            safe?.Info.Status is SafeStatus.Open or SafeStatus.Closing);
                        break;
                    case PrepareUpdate prepare:
                        var result = access.State.HasRecoveryKey ? access.Check(prepare.Pin) : Fine;
                        log?.Invoke($"PIN на обновление: {result.Outcome}");
                        if (result.Outcome == PinOutcome.Ok)
                        {
                            allowed = true;
                            SetUpdating(true);
                        }

                        answer = new PinAnswer(prepare.RequestId, result, access.State);
                        break;
                    case FinishUpdate finish:
                        if (allowed)
                            SetUpdating(false);
                        allowed = false;
                        answer = new PinAnswer(finish.RequestId, Fine, access.State);
                        break;
                    case AskRemoval ask:
                        var info = safe?.Info ?? SafeInfo.None;
                        answer = new RemovalInfo(ask.RequestId, access.State.HasRecoveryKey, open?.Invoke() ?? [],
                            info.Status is SafeStatus.Open or SafeStatus.Closing, info.Status == SafeStatus.None ? null : info.Place);
                        break;
                    case AllowRemoval allow:
                        var pin = access.State.HasRecoveryKey ? access.Check(allow.Pin) : Fine;
                        log?.Invoke($"PIN на удаление программы: {pin.Outcome}");
                        mayLift = pin.Outcome == PinOutcome.Ok;
                        answer = new PinAnswer(allow.RequestId, pin, access.State);
                        break;
                    case LiftGuard lift:
                        var may = mayLift && Lift is not null;
                        mayLift = false;
                        if (!may)
                            log?.Invoke("снять охрану просят без PIN, отказано");
                        answer = new GuardLifted(lift.RequestId, may ? [.. Lift!().Select(p => p.Line)] : null);
                        break;
                    default:
                        throw new IpcProtocolException(ErrorCode.BadMessage, "Такое сообщение от установщика страж не принимает.");
                }

                await Protocol.WriteAsync(pipe, answer, Protocol.MaxResponseBytes, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            // Стража останавливают ради обновления: запирать файлы уже незачем.
            if (allowed && !ct.IsCancellationRequested)
            {
                log?.Invoke("установщик пропал, возвращаю самозащиту");
                SetUpdating(false);
            }

            _setups.Release();
        }
    }

    private static readonly PinResult Fine = new(PinOutcome.Ok);

    /// <returns>null, если просьба не о карантине.</returns>
    private QuarantineAnswer? Quarantined(NamedPipeServerStream pipe, IpcMessage message, PinResult? confirmed)
    {
        switch (message)
        {
            case DeleteFile delete:
                return new(delete.RequestId, Fine, Quarantine!.Delete(ClientUser.Sid(pipe), delete.Id));
            case ReturnFile back:
                var pin = confirmed ?? access.Check(back.Pin);
                return new(back.RequestId, pin, pin.Outcome != PinOutcome.Ok ? null
                    : ClientUser.Sid(pipe) is { } sid && ClientUser.Session(pipe) is { } session
                    ? Quarantine!.Return(new(sid, session), back.Id, back.Folder, back.Calm) : new(QuarantineProblem.Failed));
            default:
                return null;
        }
    }

    /// <returns>null, если просьба не о сейфе.</returns>
    private SafeAnswer? Safe(NamedPipeServerStream pipe, IpcMessage message, PinResult? confirmed)
    {
        SafeAnswer WithPin(int id, string pin, Func<SafeOwner, string?> act)
        {
            var result = confirmed ?? access.Check(pin);
            if (result.Outcome != PinOutcome.Ok)
                return new(id, result, null);
            return new(id, result, ClientUser.Sid(pipe) is { } sid && ClientUser.Session(pipe) is { } session ? act(new(sid, session)) : GuardProblem.Unknown);
        }

        switch (message)
        {
            case CreateSafe create:
                // Новый сейф заворачиваем только действующей фразой: иначе у человека их стало бы две.
                return WithPin(create.RequestId, create.Pin, owner => !create.Old && !access.CheckRecoveryKey(create.Phrase)
                    ? SafeProblem.WrongPhrase : safe!.Create(owner, create.Place, create.View, create.Phrase, create.Old));
            case OpenSafe open:
                return WithPin(open.RequestId, open.Pin, owner => open.Minutes is <= 0 ? GuardProblem.Unknown
                    : safe!.Open(owner, open.Minutes is { } minutes ? TimeSpan.FromMinutes(minutes) : null));
            case ExtendSafe extend:
                return new(extend.RequestId, Fine, safe!.Extend(TimeSpan.FromMinutes(extend.Minutes)));
            case CloseSafe close:
                safe!.Close("попросил человек");
                return new(close.RequestId, Fine, null);
            case CheckSafe { On: true } check:
                // Без PIN: имена файлов страж называет, только пока сейф открыт.
                return new(check.RequestId, Fine, safe!.CheckAll());
            case CheckSafe check:
                safe!.StopCheck();
                return new(check.RequestId, Fine, null);
            case AllowInSafe allow:
                return WithPin(allow.RequestId, allow.Pin, owner => safe!.Allow(owner, allow.Exe));
            case ForbidInSafe forbid:
                return new(forbid.RequestId, Fine, safe!.Forbid(forbid.Exe));
            case ForgetSafe forget:
                return WithPin(forget.RequestId, forget.Pin, owner => safe!.Forget(owner, forget.Phrase));
            case RemoveEmptySafe remove:
                return new(remove.RequestId, Fine, ClientUser.Sid(pipe) is { } sid && ClientUser.Session(pipe) is { } session
                    ? safe!.RemoveEmpty(new(sid, session)) : GuardProblem.Unknown);
            default:
                return null;
        }
    }

    private static async Task PumpAsync(NamedPipeServerStream pipe, ChannelReader<IpcMessage> reader, CancellationToken ct)
    {
        try
        {
            await foreach (var message in reader.ReadAllAsync(ct).ConfigureAwait(false))
                await Protocol.WriteAsync(pipe, message, Protocol.MaxResponseBytes, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private NamedPipeServerStream Create(bool first) => (_address ??= new(pipeName, PipeSquatter.Report(o => Taken?.Invoke(o), log))).Open(first, (name, alone) => NamedPipeServerStreamAcl.Create(
        name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | (alone ? PipeOptions.FirstPipeInstance : PipeOptions.None), 4096, 4096, PipeAcl.Create()));
}
