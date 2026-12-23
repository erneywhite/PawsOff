using System.Globalization;

namespace PawsOff.Protection;

/// <summary>Когда файл программы появился на компьютере. Изменённый файл считается новым.</summary>
internal sealed class FirstSeen(string file)
{
    private const int Limit = 5000;
    private readonly Lock _gate = new();
    private Dictionary<string, DateTimeOffset>? _known;

    public DateTimeOffset Note(string path)
    {
        var info = new FileInfo(path);
        var key = info.Exists ? $"{info.Length}|{info.LastWriteTimeUtc.Ticks}|{path}" : "0|0|" + path;
        lock (_gate)
        {
            _known ??= Load();
            if (_known.TryGetValue(key, out var time))
                return time;
            // Служба знает только тех, кому уже отказывала, поэтому при первой встрече верим диску.
            // shortcut: вор может состарить свой файл сам; точнее будет журнал запусков.
            var now = DateTimeOffset.Now;
            var seen = info.Exists ? Appeared(info, now) : now;
            _known[key] = seen;
            try
            {
                File.AppendAllText(file, seen.ToString("O", CultureInfo.InvariantCulture) + "|" + key + "\n");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Диск полон: отказ важнее даты.
            }

            return seen;
        }
    }

    // Скопированный файл хранит старую дату правки, правленый на месте старую дату создания: берём позднюю.
    private static DateTimeOffset Appeared(FileInfo info, DateTimeOffset now)
    {
        var latest = info.CreationTimeUtc > info.LastWriteTimeUtc ? info.CreationTimeUtc : info.LastWriteTimeUtc;
        return latest < now.UtcDateTime ? new DateTimeOffset(latest).ToLocalTime() : now;
    }

    private Dictionary<string, DateTimeOffset> Load()
    {
        var result = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(file))
            return result;
        var lines = File.ReadAllLines(file);
        foreach (var line in lines.TakeLast(Limit))
        {
            var split = line.IndexOf('|');
            if (split > 0 && DateTimeOffset.TryParse(line.AsSpan(0, split), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time))
                result.TryAdd(line[(split + 1)..], time);
        }

        if (lines.Length > Limit * 2)
            File.WriteAllLines(file, lines.TakeLast(Limit));
        return result;
    }
}
