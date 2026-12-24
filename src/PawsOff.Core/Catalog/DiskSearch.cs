namespace PawsOff.Core.Catalog;

public sealed record DiskFindings(IReadOnlyList<(CatalogEntry Program, string Path)> Copies, IReadOnlyList<FoundKey> Keys);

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

    private readonly (CatalogEntry Entry, string[] Marks)[] _wanted =
        [.. catalog.Where(e => e.Searchable && e.Marks.Count > 0).Select(e => (e, e.Marks.ToArray()))];

    /// <param name="skip">Папки, куда не заходить: Windows, хранилище самой охраны, уже найденное.</param>
    public DiskFindings Run(
        IEnumerable<string> roots, IReadOnlyCollection<string> skip, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var result = new List<(CatalogEntry, string)>();
        var keys = new List<FoundKey>();
        var closed = skip.Select(s => s.TrimEnd('\\')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var queue = new Stack<(string, bool)>(roots.Select(r => (r.TrimEnd('\\'), heads is not null)));
        var seen = 0;
        while (queue.TryPop(out var next))
        {
            var (folder, lookForKeys) = next;
            ct.ThrowIfCancellationRequested();
            if (closed.Contains(folder))
                continue;
            List<(string Name, FileAttributes Attributes, long Size)> inside;
            try
            {
                inside = [.. files.GetEntries(folder.EndsWith(':') ? folder + '\\' : folder)];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                continue;
            }

            if (++seen % 1000 == 0)
                progress?.Report(seen);
            var names = inside.Select(e => e.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var match = _wanted.FirstOrDefault(w => w.Marks.All(names.Contains)).Entry;
            if (match is not null)
            {
                result.Add((match, folder));
                continue;
            }

            foreach (var (name, attributes, size) in inside)
            {
                if (attributes.HasFlag(FileAttributes.Directory) && !attributes.HasFlag(FileAttributes.ReparsePoint))
                    queue.Push((folder + '\\' + name, lookForKeys && !NoKeysInside.Contains(name)));
                else if (lookForKeys && KeyFile.IsCandidate(name, attributes, size)
                         && heads!.Read(folder + '\\' + name, KeyFile.HeadSize) is { } head && KeyFile.Recognize(head) is { } key)
                    keys.Add(new(folder + '\\' + name, key.Kind, key.HasPassword));
            }
        }

        return new(result, keys);
    }
}
