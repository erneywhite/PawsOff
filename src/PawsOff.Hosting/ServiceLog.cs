using System.Text;

namespace PawsOff.Hosting;

/// <summary>
/// Служебный журнал. Папка открыта только SYSTEM, а файл держим открытым: пока служба жива, его никто
/// не допишет, не подменит и не удалит, даже получив права на папку. Вырос до мегабайта: уходит в .old.
/// </summary>
public sealed class ServiceLog(string path, long limit = 1 << 20) : IDisposable
{
    private readonly Lock _gate = new();
    private FileStream? _file;

    // Одинаковыми строками журнал не вытеснить: подключаться к нашим каналам может любая программа.
    private const int SameAllowed = 5, Remembered = 64;
    private static readonly TimeSpan SameWithin = TimeSpan.FromMinutes(1);
    private readonly Dictionary<string, (long Since, int Count)> _recent = [];

    public void Write(string text)
    {
        lock (_gate)
        {
            Forget(Environment.TickCount64 - (long)SameWithin.TotalMilliseconds);
            if (!Repeats(text))
                Put(text);
        }
    }

    private void Put(string text)
    {
        try
        {
            if (_file?.Length > limit)
            {
                Close();
                File.Move(path, path + ".old", overwrite: true);
            }

            _file ??= new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            _file.Write(Encoding.UTF8.GetBytes($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {text}{Environment.NewLine}"));
            _file.Flush();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Диск полон: охрана важнее записи.
            try
            {
                Close();
            }
            catch (IOException)
            {
            }
        }
    }

    private bool Repeats(string text)
    {
        // Тревоги пишем все.
        if (text.StartsWith("ТРЕВОГА", StringComparison.Ordinal))
            return false;
        if (!_recent.TryGetValue(text, out var seen))
        {
            if (_recent.Count >= Remembered)
                Forget(_recent.Values.Min(r => r.Since));
            seen = (Environment.TickCount64, 0);
        }

        _recent[text] = (seen.Since, seen.Count + 1);
        return seen.Count >= SameAllowed;
    }

    // Строки, у которых минута вышла: сколько раз промолчали, говорим при этом.
    private void Forget(long before)
    {
        foreach (var (text, seen) in _recent.Where(r => r.Value.Since <= before).ToArray())
        {
            _recent.Remove(text);
            if (seen.Count > SameAllowed)
                Put($"{text} (и ещё {seen.Count - SameAllowed} раз)");
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            Forget(long.MaxValue);
            Close();
        }
    }

    private void Close()
    {
        var file = _file;
        _file = null;
        file?.Dispose();
    }
}
