namespace PawsOff.Core.Catalog;

public sealed record DiskFindings(IReadOnlyList<(CatalogEntry Program, string Path)> Copies, IReadOnlyList<FoundKey> Keys);

/// <param name="Part">Какая доля дерева пройдена, от 0 до 1. Доля папки делится поровну между вложенными, поэтому назад не идёт никогда, но и времени не показывает.</param>
public readonly record struct DiskStep(int Folders, double Part, string Folder);

/// <summary>
/// Ищет по всем дискам папки с приметами программ из каталога: переехавшие профили и забытые копии,
/// которые стилер тоже найдёт. Папки узнаёт по именам, а в файлы, похожие на ключи SSH, заглядывает:
/// читает первую строку.
/// </summary>
public sealed class DiskSearch(IScanFileSystem files, IReadOnlyList<CatalogEntry> catalog, IFileHead? heads = null)
{
    // Тут тысячи мелких файлов без расширения и учебные ключи из чужих библиотек.
    private static readonly HashSet<string> NoKeysInside = new(StringComparer.OrdinalIgnoreCase)
        { ".git", "node_modules", "site-packages", "Program Files", "Program Files (x86)" };

    private const int TellEvery = 100;

    private readonly (CatalogEntry Entry, string[] Marks)[] _wanted =
        [.. catalog.Where(e => e.Searchable && e.Marks.Count > 0).Select(e => (e, e.Marks.ToArray()))];

    /// <param name="skip">Папки, куда не заходить: Windows, хранилище самой охраны, уже найденное.</param>
    public DiskFindings Run(
        IEnumerable<string> roots, IReadOnlyCollection<string> skip, IProgress<DiskStep>? progress = null, CancellationToken ct = default)
    {
        var result = new List<(CatalogEntry, string)>();
        var keys = new List<FoundKey>();
        var closed = skip.Select(s => s.TrimEnd('\\')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var start = roots.Select(r => r.TrimEnd('\\')).ToArray();
        var queue = new Stack<(string, bool, double)>(start.Select(r => (r, heads is not null, 1.0 / start.Length)));
        var (seen, done, told) = (0, 0.0, 0L);
        while (queue.TryPop(out var next))
        {
            var (folder, lookForKeys, share) = next;
            ct.ThrowIfCancellationRequested();
            seen++;
            if (progress is not null && Environment.TickCount64 - told >= TellEvery)
            {
                told = Environment.TickCount64;
                progress.Report(new(seen, done, folder));
            }

            if (closed.Contains(folder))
            {
                done += share;
                continue;
            }

            List<(string Name, FileAttributes Attributes, long Size)> inside;
            try
            {
                inside = [.. files.GetEntries(folder.EndsWith(':') ? folder + '\\' : folder)];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                done += share;
                continue;
            }

            var match = Match(inside.Select(e => e.Name));
            if (match is not null)
            {
                done += share;
                result.Add((match, folder));
                continue;
            }

            var folders = inside.Count(e => IsFolder(e.Attributes));
            if (folders == 0)
                done += share;
            foreach (var (name, attributes, size) in inside)
            {
                if (IsFolder(attributes))
                    queue.Push((folder + '\\' + name, lookForKeys && !NoKeysInside.Contains(name), share / folders));
                else if (lookForKeys && KeyFile.IsCandidate(name, attributes, size)
                         && heads!.Read(folder + '\\' + name, KeyFile.HeadSize) is { } head && KeyFile.Recognize(head) is { } key)
                    keys.Add(new(folder + '\\' + name, key.Kind, key.HasPassword));
            }
        }

        progress?.Report(new(seen, 1, ""));
        return new(result, keys);
    }

    /// <summary>Чьи данные лежат в папке; null, если это не похоже ни на одну программу или папки нет.</summary>
    public CatalogEntry? Recognize(string folder)
    {
        try
        {
            return files.GetAttributes(folder) is { } attributes && IsFolder(attributes) ? Match(files.GetNames(folder)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            return null;
        }
    }

    // В ссылки не заходим: по ним можно ходить кругами, а то, что за ними, найдётся и так.
    private static bool IsFolder(FileAttributes attributes) =>
        attributes.HasFlag(FileAttributes.Directory) && !attributes.HasFlag(FileAttributes.ReparsePoint);

    private CatalogEntry? Match(IEnumerable<string> inside)
    {
        var names = inside.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _wanted.FirstOrDefault(w => w.Marks.All(names.Contains)).Entry;
    }
}
