using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;

namespace PawsOff.Ipc;

/// <summary>Сторона приложения: одно соединение со службой.</summary>
public sealed class PipeClient : IAsyncDisposable
{
    private readonly NamedPipeClientStream _stream;
    private readonly SemaphoreSlim _write = new(1, 1);

    private PipeClient(NamedPipeClientStream stream) => _stream = stream;

    /// <param name="requireSystemServer">
    /// Проверить, что канал принадлежит SYSTEM, иначе любая программа может изобразить службу и
    /// показывать «всё спокойно». Выключается только для отладки со службой в консоли.
    /// </param>
    public static async Task<PipeClient> ConnectAsync(
        string pipeName = PipeNames.Default, bool requireSystemServer = true,
        TimeSpan? timeout = null, CancellationToken ct = default)
    {
        // Identification: даже поддельный сервер не сможет действовать от нашего имени.
        var stream = new NamedPipeClientStream(
            ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        var client = new PipeClient(stream);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout ?? TimeSpan.FromSeconds(3));
            await stream.ConnectAsync(limit.Token).ConfigureAwait(false);
            if (requireSystemServer)
                VerifyServerIsSystem(stream);
            await client.SendAsync(new Hello(), limit.Token).ConfigureAwait(false);
            var answer = await client.ReadAsync(limit.Token).ConfigureAwait(false);
            if (answer is Error error)
                throw new IpcProtocolException(error.Code, error.Message);
            if (answer is not Welcome)
                throw new IpcProtocolException(ErrorCode.BadMessage, "Служба не поздоровалась.");
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task SendAsync(IpcMessage message, CancellationToken ct = default)
    {
        await _write.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Protocol.WriteAsync(_stream, message, Protocol.MaxRequestBytes, ct).ConfigureAwait(false);
        }
        finally
        {
            _write.Release();
        }
    }

    public Task<IpcMessage?> ReadAsync(CancellationToken ct = default) =>
        Protocol.ReadAsync(_stream, Protocol.MaxResponseBytes, ct);

    public static bool IsSystemOwner(IdentityReference? owner) =>
        owner is SecurityIdentifier sid && sid.IsWellKnown(WellKnownSidType.LocalSystemSid);

    private static void VerifyServerIsSystem(NamedPipeClientStream stream)
    {
        var owner = stream.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
        if (!IsSystemOwner(owner))
            throw new UnauthorizedAccessException("Канал принадлежит не службе SYSTEM, возможна подмена.");
    }

    public async ValueTask DisposeAsync() => await _stream.DisposeAsync().ConfigureAwait(false);
}
