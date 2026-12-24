using System.IO.Pipes;
using System.Security.Principal;
using PawsOff.Core;

namespace PawsOff.Ipc;

/// <summary>Кто занял имя нашего канала. Пока он работает, наш канал не откроется.</summary>
public static class PipeSquatter
{
    /// <returns>null, если узнать не вышло или это мы сами.</returns>
    public static ProcessKey? Find(string pipeName)
    {
        try
        {
            // Anonymous: чужой канал не узнает о нас ничего и не сможет действовать от имени SYSTEM.
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.None, TokenImpersonationLevel.Anonymous);
            pipe.Connect(500);
            var pid = PipeClient.ServerPidOf(pipe);
            return pid != 0 && pid != Environment.ProcessId && ProcessClock.Of(pid) is { } start ? new(pid, start) : null;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }
}
