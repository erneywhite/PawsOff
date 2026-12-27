using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PawsOff.Core;

public interface IJournalEntry
{
    Guid Id { get; }
    DateTimeOffset Time { get; }
}

public sealed class Journal(string path, bool hold = false, long limit = JournalFile<DenialEvent>.DefaultLimit) : JournalFile<DenialEvent>(path, hold, limit);

/// <summary>
/// Журнал в JSON Lines. Строки только дописываются: изменившееся событие пишется ещё раз с тем же
/// Id, при чтении берётся последняя запись. Битые строки (обрыв при выключении питания) пропускаются.
/// С hold файл всё время открыт, и посторонний его не допишет и не удалит.
/// Вырос до предела: остаётся свежая половина, прежний файл целиком уходит в .old.
/// </summary>
public class JournalFile<T>(string path, bool hold = false, long limit = JournalFile<T>.DefaultLimit) : IDisposable where T : class, IJournalEntry
{
    /// <summary>Десятки тысяч событий. Вор, который плодит процессы, не займёт диск и не затянет запуск службы.</summary>
    public const long DefaultLimit = 16 << 20;

    private static readonly JsonSerializerOptions Options = new()
    {
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
        RespectNullableAnnotations = true,
    };

    private readonly Lock _gate = new();
    private FileStream? _held;
    // Когда не вышло урезать в прошлый раз, следующая попытка позже.
    private long _delay;

    public string Path { get; } = path;

    public void Append(T entry)
    {
        var line = JsonSerializer.Serialize(entry, Options) + "\n";
        lock (_gate)
        {
            var stream = _held ?? Open();
            try
            {
                Write(stream, line);
                if (hold)
                    _held = stream;
            }
            catch
            {
                _held = null;
                stream.Dispose();
                throw;
            }

            var full = stream.Length > limit + _delay;
            if (!hold || full)
            {
                _held = null;
                stream.Dispose();
            }

            if (full)
                Trim();
        }
    }

    // Под блокировкой, файл закрыт. Не вышло, так журнал просто длиннее: событие важнее порядка.
    private void Trim()
    {
        var fresh = Path + ".tmp";
        try
        {
            var kept = new Stack<byte[]>();
            var size = 0L;
            foreach (var entry in Load().Reverse())
            {
                var line = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entry, Options) + "\n");
                if ((size += line.Length) > limit / 2)
                    break;
                kept.Push(line);
            }

            using (var stream = new FileStream(fresh, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                foreach (var line in kept)
                    stream.Write(line);
                stream.Flush(flushToDisk: true);
            }

            File.Replace(fresh, Path, Path + ".old");
            _delay = 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _delay += limit / 4;
        }
    }

    private FileStream Open()
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!);
        return new FileStream(Path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
    }

    private static void Write(FileStream stream, string line)
    {
        // Обрезанная последняя строка не должна склеиться с новой.
        if (stream.Length > 0)
        {
            stream.Seek(-1, SeekOrigin.End);
            if (stream.ReadByte() != '\n')
                line = "\n" + line;
        }

        stream.Seek(0, SeekOrigin.End);
        stream.Write(Encoding.UTF8.GetBytes(line));
        stream.Flush(flushToDisk: true);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _held?.Dispose();
            _held = null;
        }
    }

    /// <summary>Последние <paramref name="max"/> событий, старые впереди.</summary>
    public IReadOnlyList<T> Read(int max = int.MaxValue)
    {
        lock (_gate)
        {
            if (hold)
                _held ??= Open();
            return Load().TakeLast(max).ToArray();
        }
    }

    private T[] Load()
    {
        if (!File.Exists(Path))
            return [];
        var byId = new Dictionary<Guid, T>();
        using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            try
            {
                if (JsonSerializer.Deserialize<T>(line, Options) is { } entry)
                    byId[entry.Id] = entry;
            }
            catch (JsonException)
            {
            }
        }

        return [.. byId.Values.OrderBy(e => e.Time)];
    }
}
