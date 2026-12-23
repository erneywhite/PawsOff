using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PawsOff.Core;

/// <summary>
/// Журнал в JSON Lines. Строки только дописываются: изменившееся событие пишется ещё раз с тем же
/// Id, при чтении берётся последняя запись. Битые строки (обрыв при выключении питания) пропускаются.
/// shortcut: файл растёт без ограничения, ротацию сделать до первого выпуска.
/// </summary>
public sealed class Journal(string path)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
        RespectNullableAnnotations = true,
    };

    private readonly Lock _gate = new();

    public string Path { get; } = path;

    public void Append(DenialEvent entry)
    {
        var line = JsonSerializer.Serialize(entry, Options) + "\n";
        lock (_gate)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!);
            using var stream = new FileStream(Path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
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
    }

    /// <summary>Последние <paramref name="max"/> событий, старые впереди.</summary>
    public IReadOnlyList<DenialEvent> Read(int max = int.MaxValue)
    {
        var byId = new Dictionary<Guid, DenialEvent>();
        lock (_gate)
        {
            if (!File.Exists(Path))
                return [];
            using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (reader.ReadLine() is { } line)
            {
                try
                {
                    if (JsonSerializer.Deserialize<DenialEvent>(line, Options) is { } entry)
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
