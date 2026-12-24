using System.IO.Pipes;
using System.Security.Principal;
using PawsOff.Core;

namespace PawsOff.Ipc;

/// <summary>Кто занял имя нашего канала. Мы уже переехали, но случайно такое имя не занимают.</summary>
public static class PipeSquatter
{
    /// <summary>Поиск занявшего в стороне: он может и не отвечать, а канал ждут.</summary>
    internal static Action<string> Report(Action<ProcessKey> found, Action<string>? log) => name => Background.Start(() =>
    {
        var other = Find(name);
        log?.Invoke($"имя канала {name} занято{(other is { } p ? $", pid {p.Pid}" : ", кем, узнать не вышло")}: переехал на другое");
        if (other is { } known)
            found(known);
    }, m => log?.Invoke(m));

    /// <returns>null, если узнать не вышло или это мы сами.</returns>
    public static ProcessKey? Find(string pipeName)
    {
        try
        {
            // Anonymous: чужой канал не узнает о нас ничего и не сможет действовать от имени SYSTEM.
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.None, TokenImpersonationLevel.Anonymous);
            pipe.Connect(3000);
            var pid = PipeClient.ServerPidOf(pipe);
            return pid != 0 && pid != Environment.ProcessId && ProcessClock.Of(pid) is { } start ? new(pid, start) : null;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }
}
