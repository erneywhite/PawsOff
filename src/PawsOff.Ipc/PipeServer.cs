using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading.Channels;
using PawsOff.Core;

namespace PawsOff.Ipc;

/// <summary>
/// Сторона службы. Клиент проверяется сразу после подключения; не прошедший получает ошибку и
/// отключается, поэтому он не видит журнала и не может отправить решение.
/// </summary>
public sealed class PipeServer(
    GuardHost host, IClientVerifier verifier, string pipeName = PipeNames.Default, Action<string>? log = null)
{
    private const int MaxClients = 8;
    private const int QueueLimit = 2048;

    private readonly ConcurrentDictionary<Channel<IpcMessage>, NamedPipeServerStream> _clients = new();

    public async Task RunAsync(CancellationToken ct)
    {
        void OnEvent(DenialEvent e) => Broadcast(new EventChanged(e));
        void OnProgram(ProtectedProgramState p) => Broadcast(new ProgramChanged(p));
        void OnSelf(SelfEvent e) => Broadcast(new SelfChanged(e));
        host.EventChanged += OnEvent;
        if (host.Self is not null)
            host.Self.Changed += OnSelf;
        host.ProgramChanged += OnProgram;
        NamedPipeServerStream? listener = null;
        var connections = new List<Task>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (listener is null)
                {
                    try
                    {
                        listener = Create(first: true);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Имя занято: возможно, чужой процесс изображает службу. Охрана работает дальше.
                        log?.Invoke($"Канал {pipeName} не создан: {ex.Message}");
                        await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                        continue;
                    }
                }

                await listener.WaitForConnectionAsync(ct).ConfigureAwait(false);
                var connected = listener;
                // Следующий экземпляр создаётся до обслуживания, чтобы имя канала не освобождалось.
                listener = Create(first: false);
                connections.RemoveAll(t => t.IsCompleted);
                connections.Add(ServeAsync(connected, ct));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            host.EventChanged -= OnEvent;
            if (host.Self is not null)
                host.Self.Changed -= OnSelf;
            host.ProgramChanged -= OnProgram;
            listener?.Dispose();
            await Task.WhenAll(connections).ConfigureAwait(false);
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var queue = Channel.CreateBounded<IpcMessage>(QueueLimit);
        Task? writer = null;

        AccessState State() => host.Access?.State ?? new AccessState(false, false);

        void Answer(int id, string what, Func<IAccess, PinResult> ask)
        {
            var result = host.Access is { } access ? ask(access) : new PinResult(PinOutcome.Unavailable);
            log?.Invoke($"{what}: {result.Outcome}");
            Send(queue, new PinAnswer(id, result, State()));
        }

        string? user = null;

        // Поиск идёт секунды, поэтому цикл чтения его не ждёт: решение по замороженному важнее.
        void SendPrograms(bool fresh)
        {
            if (host.Registry is not { } registry || (user ??= ClientUser.Sid(pipe)) is not { } sid)
                return;
            _ = Task.Run(() =>
            {
                try
                {
                    Send(queue, new Programs(registry.Get(sid, fresh)));
                }
                catch (Exception ex)
                {
                    log?.Invoke("поиск программ не удался: " + ex);
                }
            }, CancellationToken.None);
        }

        void OnFound(string whose)
        {
            if (whose == user)
                SendPrograms(fresh: false);
        }

        try
        {
            if (_clients.Count >= MaxClients || !verifier.Verify(pipe))
            {
                log?.Invoke("Отклонено подключение к каналу.");
                await RefuseAsync(pipe, new Error(ErrorCode.NotAllowed, "Подключение отклонено."), ct).ConfigureAwait(false);
                return;
            }

            using (var helloTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                helloTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                if (await Protocol.ReadAsync(pipe, Protocol.MaxRequestBytes, helloTimeout.Token).ConfigureAwait(false) is not Hello)
                    throw new IpcProtocolException(ErrorCode.BadMessage, "Первым должно идти приветствие.");
            }

            _clients[queue] = pipe;
            writer = PumpAsync(pipe, queue.Reader, stop.Token);
            Send(queue, new Welcome());
            user = ClientUser.Sid(pipe);
            if (host.Registry is not null)
                host.Registry.Changed += OnFound;

            while (await Protocol.ReadAsync(pipe, Protocol.MaxRequestBytes, stop.Token).ConfigureAwait(false) is { } message)
            {
                switch (message)
                {
                    case GetSnapshot:
                        Send(queue, new Snapshot(host.Programs, host.Settings, State()));
                        host.Self?.Visit(events =>
                        {
                            foreach (var e in events)
                                Send(queue, new SelfChanged(e));
                        });
                        host.VisitEvents(events =>
                        {
                            foreach (var e in events)
                                Send(queue, new EventChanged(e));
                            Send(queue, new SnapshotEnd());
                        });
                        break;
                    case Decide decide:
                        var result = await host.DecideAsync(decide.EventId, decide.Decision, stop.Token).ConfigureAwait(false);
                        Send(queue, new DecisionResult(decide.RequestId, result.Success, result.Error));
                        break;
                    case SetPin set:
                        Answer(set.RequestId, "смена PIN", a => a.SetPin(set.OldPin, set.NewPin));
                        break;
                    case PauseGuard pause:
                        Answer(pause.RequestId, "выключение охраны", _ => host.Pause(pause.Pin));
                        break;
                    case NewRecoveryKey create:
                        Answer(create.RequestId, "новый ключ восстановления", a => a.NewRecoveryKey(create.Pin));
                        break;
                    case ConfirmRecoveryKey confirm:
                        Answer(confirm.RequestId, "проверка нового ключа восстановления", a => a.ConfirmRecoveryKey(confirm.Key));
                        break;
                    case GetPrograms:
                        SendPrograms(fresh: true);
                        break;
                    case GuardProgram add:
                        user ??= ClientUser.Sid(pipe);
                        var added = host.Registry is { } registry && user is not null
                            ? await Task.Run(() => registry.Guard(user, add.Id), stop.Token).ConfigureAwait(false) : new(false, GuardProblem.Unknown);
                        log?.Invoke($"сторожить {add.Id}: {(added.Success ? "принято" : added.Error)}");
                        SendPrograms(fresh: false);
                        Send(queue, new DecisionResult(add.RequestId, added.Success, added.Error));
                        break;
                    case AddPlaces places:
                        user ??= ClientUser.Sid(pipe);
                        if (host.Registry is { } known && user is not null)
                        {
                            var list = await Task.Run(() =>
                            {
                                known.Learn(user, places.Paths);
                                return known.Get(user, fresh: false);
                            }, stop.Token).ConfigureAwait(false);
                            Send(queue, new Programs(list));
                        }

                        log?.Invoke($"копии с дисков: {places.Paths.Count}");
                        Send(queue, new DecisionResult(places.RequestId, true, null));
                        break;
                    case KeepMove keep:
                        user ??= ClientUser.Sid(pipe);
                        if (host.Registry is { } asked && user is not null)
                            asked.KeepMove(user, keep.Id);
                        log?.Invoke($"сторожить на новом месте: {keep.Id}");
                        SendPrograms(fresh: false);
                        Send(queue, new DecisionResult(keep.RequestId, true, null));
                        break;
                    case SkipPrograms skip:
                        user ??= ClientUser.Sid(pipe);
                        Answer(skip.RequestId, "не сторожить " + string.Join(", ", skip.Ids),
                            _ => user is null ? new PinResult(PinOutcome.Unavailable) : host.Skip(user, skip.Ids, skip.Pin));
                        SendPrograms(fresh: false);
                        break;
                    case TrustPlugins trust:
                        Answer(trust.RequestId, "признать плагины " + trust.Id, _ => host.Trust(trust.Id, trust.Hashes, trust.Pin));
                        break;
                    default:
                        throw new IpcProtocolException(ErrorCode.BadMessage, "Такое сообщение служба не принимает.");
                }
            }
        }
        catch (IpcProtocolException ex)
        {
            log?.Invoke("Клиент отключён: " + ex.Message);
            // Пока писатель жив, в канал пишет только он, поэтому ошибка идёт через очередь.
            if (writer is null)
                await RefuseAsync(pipe, new Error(ex.Code, ex.Message), ct).ConfigureAwait(false);
            else
                queue.Writer.TryWrite(new Error(ex.Code, ex.Message));
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            log?.Invoke("Ошибка соединения: " + ex);
        }
        finally
        {
            if (host.Registry is not null)
                host.Registry.Changed -= OnFound;
            _clients.TryRemove(queue, out _);
            queue.Writer.TryComplete();
            if (writer is not null)
            {
                // Не читающий клиент не должен держать службу.
                stop.CancelAfter(TimeSpan.FromSeconds(2));
                await writer.ConfigureAwait(false);
            }

            pipe.Dispose();
        }
    }

    private static async Task RefuseAsync(NamedPipeServerStream pipe, Error error, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            // Читаем то, что клиент уже шлёт, одновременно с ответом, чтобы не ждать друг друга. Заодно даём
            // клиенту прочитать ответ и отключиться первым, иначе закрытие сбросит буфер.
            var drain = DrainAsync(pipe, timeout.Token);
            await Protocol.WriteAsync(pipe, error, Protocol.MaxResponseBytes, timeout.Token).ConfigureAwait(false);
            await drain.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
        }
    }

    private static async Task DrainAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        var sink = new byte[256];
        while (await pipe.ReadAsync(sink, ct).ConfigureAwait(false) > 0)
        {
        }
    }

    private async Task PumpAsync(NamedPipeServerStream pipe, ChannelReader<IpcMessage> reader, CancellationToken ct)
    {
        try
        {
            await foreach (var message in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await Protocol.WriteAsync(pipe, message, Protocol.MaxResponseBytes, ct).ConfigureAwait(false);
                }
                catch (IpcProtocolException ex)
                {
                    log?.Invoke("Сообщение не отправлено: " + ex.Message);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private void Send(Channel<IpcMessage> queue, IpcMessage message)
    {
        // Переполненная очередь значит, что клиент перестал читать: отключаем.
        if (!queue.Writer.TryWrite(message) && _clients.TryRemove(queue, out var pipe))
            pipe.Dispose();
    }

    private void Broadcast(IpcMessage message)
    {
        foreach (var queue in _clients.Keys)
            Send(queue, message);
    }

    private NamedPipeServerStream Create(bool first) =>
        NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None),
            // С нулевым буфером запись ждёт читающего, и встречные сообщения блокируют друг друга.
            inBufferSize: 4096,
            outBufferSize: 4096,
            pipeSecurity: PipeAcl.Create());
}

public static class PipeNames
{
    public const string Default = "PawsOff.service.v1";
}

/// <summary>Права на канал (приём из eBackup).</summary>
public static class PipeAcl
{
    /// <summary>Канал между службой и стражем: даже администратору там делать нечего.</summary>
    public static PipeSecurity CreateForSystem()
    {
        var security = Create(administratorsOnly: true);
        security.PurgeAccessRules(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        return security;
    }

    public static PipeSecurity Create(bool administratorsOnly = false)
    {
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        using var current = WindowsIdentity.GetCurrent();
        var isSystem = current.User == system;

        var security = new PipeSecurity();
        // Владельца SYSTEM проверяет приложение. Без явного назначения им станут «Администраторы».
        if (isSystem)
            security.SetOwner(system);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        Add(security, new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny);
        Add(security, system, PipeAccessRights.FullControl, AccessControlType.Allow);
        Add(security, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow);
        // Пользователь за компьютером может подключиться, но не создать свой экземпляр канала.
        if (!administratorsOnly)
            Add(security, new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
                PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow);
        // Отладка из консоли: не-SYSTEM должен уметь создать следующий экземпляр своего канала.
        if (!isSystem && current.User is { } user)
            Add(security, user, PipeAccessRights.FullControl, AccessControlType.Allow);
        return security;
    }

    private static void Add(PipeSecurity security, SecurityIdentifier sid, PipeAccessRights rights, AccessControlType type) =>
        security.AddAccessRule(new PipeAccessRule(sid, rights, type));
}
