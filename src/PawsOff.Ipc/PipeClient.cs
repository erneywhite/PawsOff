using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using PawsOff.Core;

namespace PawsOff.Ipc;

/// <summary>Сторона приложения: одно соединение со службой. Так же служба подключается к стражу.</summary>
public sealed class PipeClient : IAsyncDisposable
{
    private readonly NamedPipeClientStream _stream;
    private readonly SemaphoreSlim _write = new(1, 1);

    /// <summary>Под этим ключом в ошибке лежит, кто открыл канал вместо нас.</summary>
    internal const string Impostor = "PawsOff.Impostor";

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
            ".", PipeAddress.Find(pipeName), PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        var client = new PipeClient(stream);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout ?? TimeSpan.FromSeconds(3));
            await stream.ConnectAsync(limit.Token).ConfigureAwait(false);
            if (requireSystemServer)
            {
                try
                {
                    VerifyServerIsSystem(stream);
                }
                catch (UnauthorizedAccessException ex)
                {
                    if (ProcessClock.Of(ServerPidOf(stream)) is { } start)
                        ex.Data[Impostor] = new ProcessKey(ServerPidOf(stream), start);
                    throw;
                }
            }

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

    /// <summary>Номер процесса на другом конце; 0, если Windows его не сказала.</summary>
    public int ServerPid => ServerPidOf(_stream);

    internal static int ServerPidOf(NamedPipeClientStream pipe) => GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid) ? (int)pid : 0;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint pid);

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

    public static void VerifyServerIsSystem(NamedPipeClientStream stream)
    {
        var owner = stream.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
        if (!IsSystemOwner(owner))
            throw new UnauthorizedAccessException("Канал принадлежит не службе SYSTEM, возможна подмена.");
    }

    public async ValueTask DisposeAsync() => await _stream.DisposeAsync().ConfigureAwait(false);
}
