namespace PawsOff.Core.Catalog;

/// <summary>
/// Ищет по всем дискам папки с приметами программ из каталога: переехавшие профили и забытые копии,
/// которые стилер тоже найдёт. Смотрит только на имена.
/// </summary>
public sealed class DiskSearch(IScanFileSystem files, IReadOnlyList<CatalogEntry> catalog)
{
    private readonly (CatalogEntry Entry, string[] Marks)[] _wanted =
        [.. catalog.Where(e => e.Searchable && e.Marks.Count > 0).Select(e => (e, e.Marks.ToArray()))];

    /// <param name="skip">Папки, куда не заходить: Windows, хранилище самой охраны, уже найденное.</param>
    public IReadOnlyList<(CatalogEntry Program, string Path)> Run(
        IEnumerable<string> roots, IReadOnlyCollection<string> skip, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var result = new List<(CatalogEntry, string)>();
        var closed = skip.Select(s => s.TrimEnd('\\')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var queue = new Stack<string>(roots.Select(r => r.TrimEnd('\\')));
        var seen = 0;
        while (queue.TryPop(out var folder))
        {
            ct.ThrowIfCancellationRequested();
            if (closed.Contains(folder))
                continue;
            List<(string Name, FileAttributes Attributes)> inside;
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

            foreach (var (name, attributes) in inside)
            {
                if (attributes.HasFlag(FileAttributes.Directory) && !attributes.HasFlag(FileAttributes.ReparsePoint))
                    queue.Push(folder + '\\' + name);
            }
        }

        return result;
    }
}
