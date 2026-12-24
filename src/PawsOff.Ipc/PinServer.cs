using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Threading.Channels;
using PawsOff.Core;

namespace PawsOff.Ipc;

/// <summary>
/// Сторона стража для окна. PIN и ключ идут сюда напрямую, служба их не видит. Верный PIN разрешает ровно то,
/// что человек видел в окне, и один раз: само действие потом выполняет служба.
/// </summary>
public sealed class PinServer(AccessGate access, IClientVerifier verifier, string pipeName = PinServer.PipeName, Action<string>? log = null)
{
    public const string PipeName = "PawsOff.pin.v1";
    private const int MaxClients = 8, MostItems = 200;

    /// <summary>Канал для службы, запущенной в консоли: стража там нет.</summary>
    public static string NameFor(string servicePipe) => servicePipe == PipeNames.Default ? PipeName : servicePipe + ".pin";

    private readonly ConcurrentDictionary<Channel<IpcMessage>, byte> _clients = new();
    private int _alarmWaits;
    private ProcessKey? _squatter;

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

    private void TellAlarm(Channel<IpcMessage> queue)
    {
        if (Interlocked.Exchange(ref _alarmWaits, 0) == 1 && !queue.Writer.TryWrite(new GuardAlarm()))
            Volatile.Write(ref _alarmWaits, 1);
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
                    log?.Invoke($"канал PIN: {ex.Message}");
                    if (PipeSquatter.Find(pipeName) is { } other && other != _squatter)
                    {
                        _squatter = other;
                        Taken?.Invoke(other);
                    }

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
        var queue = Channel.CreateBounded<IpcMessage>(64);
        Task? writer = null;
        try
        {
            if (_clients.Count >= MaxClients || !verifier.Verify(pipe))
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
            _clients[queue] = 0;
            TellAlarm(queue);
            while (await Protocol.ReadAsync(pipe, Protocol.MaxRequestBytes, stop.Token).ConfigureAwait(false) is { } message)
            {
                var (id, what, result) = message switch
                {
                    SetPin set => (set.RequestId, "смена PIN", access.SetPin(set.OldPin, set.NewPin)),
                    NewRecoveryKey create => (create.RequestId, "новый ключ восстановления", access.NewRecoveryKey(create.Pin)),
                    ConfirmRecoveryKey confirm => (confirm.RequestId, "проверка нового ключа восстановления", access.ConfirmRecoveryKey(confirm.Key)),
                    Allow allow when allow.Action.Ids.Count <= MostItems && allow.Action.Hashes.Count <= MostItems =>
                        (allow.RequestId, $"PIN на {allow.Action.Kind} {string.Join(", ", allow.Action.Ids)}", access.Allow(allow.Action, allow.Pin)),
                    _ => throw new IpcProtocolException(ErrorCode.BadMessage, "Такое сообщение канал PIN не принимает."),
                };
                log?.Invoke($"{what}: {result.Outcome}");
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

    private NamedPipeServerStream Create(bool first) => NamedPipeServerStreamAcl.Create(
        pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None), 4096, 4096, PipeAcl.Create());
}
