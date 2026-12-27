using System.ComponentModel;

namespace PawsOff.App;

/// <summary>
/// Ошибка в одном окне не должна уронить остальные: без них человек не увидит ни алерта, ни вопроса о PIN. Но если ошибки идут
/// подряд, лучше упасть, и служба поднимет окно заново.
/// </summary>
public sealed class WindowFailures(Func<DateTime>? now = null)
{
    private const int Most = 5, LongestLog = 256 << 10;
    private static readonly TimeSpan Within = TimeSpan.FromMinutes(1);
    private readonly Func<DateTime> _now = now ?? (() => DateTime.UtcNow);
    private readonly Queue<DateTime> _recent = [];

    /// <returns>Работать ли дальше.</returns>
    public bool Survive(Exception failure, string log)
    {
        var time = _now();
        while (_recent.TryPeek(out var first) && time - first > Within)
            _recent.Dequeue();
        _recent.Enqueue(time);
        try
        {
            PlainRights.Run(() =>
            {
                if (new FileInfo(log) is { Exists: true, Length: > LongestLog })
                    File.Delete(log);
                Directory.CreateDirectory(Path.GetDirectoryName(log)!);
                File.AppendAllText(log, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {failure}{Environment.NewLine}");
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            // Не записали, но окно важнее записи.
        }

        return failure is not OutOfMemoryException && _recent.Count <= Most;
    }
}
