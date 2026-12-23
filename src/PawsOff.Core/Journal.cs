using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PawsOff.Core;

public interface IJournalEntry
{
    Guid Id { get; }
    DateTimeOffset Time { get; }
}

public sealed class Journal(string path, bool hold = false) : JournalFile<DenialEvent>(path, hold);

/// <summary>
/// Журнал в JSON Lines. Строки только дописываются: изменившееся событие пишется ещё раз с тем же
/// Id, при чтении берётся последняя запись. Битые строки (обрыв при выключении питания) пропускаются.
/// С hold файл всё время открыт, и посторонний его не допишет и не удалит.
/// shortcut: файл растёт без ограничения, ротацию сделать до первого выпуска.
/// </summary>
public class JournalFile<T>(string path, bool hold = false) : IDisposable where T : class, IJournalEntry
{
    private static readonly JsonSerializerOptions Options = new()
    {
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
        RespectNullableAnnotations = true,
    };

    private readonly Lock _gate = new();
    private FileStream? _held;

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

            if (!hold)
                stream.Dispose();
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
        var byId = new Dictionary<Guid, T>();
        lock (_gate)
        {
            if (hold)
                _held ??= Open();
            if (!File.Exists(Path))
                return [];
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
        }

        return byId.Values.OrderBy(e => e.Time).TakeLast(max).ToArray();
    }
}
