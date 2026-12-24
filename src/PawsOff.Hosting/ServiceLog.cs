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
            if (Repeats(ref text))
                return;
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
    }

    private bool Repeats(ref string text)
    {
        var now = Environment.TickCount64;
        var (since, count) = _recent.GetValueOrDefault(text, (now, 0));
        if (now - since < SameWithin.TotalMilliseconds)
        {
            if (count == 0 && _recent.Count >= Remembered)
                _recent.Clear();
            _recent[text] = (since, count + 1);
            return count >= SameAllowed;
        }

        _recent[text] = (now, 1);
        if (count > SameAllowed)
            text += $" (и ещё {count - SameAllowed} раз за это время)";
        return false;
    }

    public void Dispose()
    {
        lock (_gate)
            Close();
    }

    private void Close()
    {
        var file = _file;
        _file = null;
        file?.Dispose();
    }
}
