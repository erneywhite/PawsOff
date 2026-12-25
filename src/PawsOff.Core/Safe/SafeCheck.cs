namespace PawsOff.Core.Safe;

/// <param name="Data">Файл на диске: его имя ничего не выдаёт.</param>
/// <param name="Path">Имя внутри сейфа; пусто, если не расшифровалось и оно.</param>
public sealed record SafeDamage(string Data, string Path);

/// <summary>Читает файлы сейфа целиком и ищет те, что не читаются. Сам ничего не меняет.</summary>
public static class SafeCheck
{
    /// <param name="pick">Какие файлы на диске проверять. Имена обходим все.</param>
    /// <param name="read">Сколько байт на диске прочитали с прошлого раза.</param>
    public static IReadOnlyList<SafeDamage> Run(SafeStore store, Func<string, bool> pick, CancellationToken ct = default, Action<long>? read = null)
    {
        var found = new List<SafeDamage>();
        var folders = new Stack<string>([""]);
        while (folders.TryPop(out var folder))
        {
            foreach (var node in List(store, folder))
            {
                ct.ThrowIfCancellationRequested();
                var path = folder.Length == 0 ? node.Name : folder + '\\' + node.Name;
                if (node.IsFolder)
                    folders.Push(path);
                else if (pick(node.Data) && !store.Reads(node, ct, read))
                    found.Add(new(node.Data, path));
            }
        }

        found.AddRange(store.Unreadable.Where(pick).Select(u => new SafeDamage(u, "")));
        return found;
    }

    // Пока мы идём, сейф могли открыть и папку удалить.
    private static IReadOnlyList<SafeNode> List(SafeStore store, string folder)
    {
        try
        {
            return store.List(folder);
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
    }
}
