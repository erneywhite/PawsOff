using System.Globalization;

namespace PawsOff.Protection;

/// <summary>Когда служба впервые увидела файл программы. Изменённый файл считается новым.</summary>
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
            var now = DateTimeOffset.Now;
            _known[key] = now;
            try
            {
                File.AppendAllText(file, now.ToString("O", CultureInfo.InvariantCulture) + "|" + key + "\n");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Диск полон: отказ важнее даты.
            }

            return now;
        }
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
