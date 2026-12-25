using System.Diagnostics.CodeAnalysis;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PawsOff.Core.Safe;

/// <summary>Файл или папка сейфа.</summary>
/// <param name="Cipher">Файл или папка на диске, которые его изображают.</param>
/// <param name="Data">Файл с содержимым, а у папки файл с её номером.</param>
/// <param name="FolderId">Номер папки; у файла null.</param>
public sealed record SafeNode(string Name, string Cipher, string Data, string? FolderId)
{
    public bool IsFolder => FolderId is not null;
}

/// <summary>
/// Дерево сейфа поверх зашифрованной папки. Пока сейф открыт, пишет в него только страж, поэтому прочитанные списки
/// папок держим в памяти и диску не верим повторно. Регистр в именах не различаем, как и вся Windows, а в шифротексте
/// он разный: искать приходится по списку, а не по имени на диске.
/// </summary>
public sealed class SafeStore : IDisposable
{
    private const string RootId = "";
    private readonly string _root;
    private readonly SafeKey _key;
    private readonly SafeNames _names;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Dictionary<string, SafeNode>> _folders = [];
    private readonly HashSet<string> _unreadable = new(StringComparer.OrdinalIgnoreCase);

    private SafeStore(string root, SafeKey key, SafeConfig config) => (_root, _key, _names) = (root, key, new(key, config));

    /// <summary>Что лежит в сейфе, но не читается: испорченное или не наше. Прятать это молча нельзя.</summary>
    public IReadOnlyCollection<string> Unreadable
    {
        get
        {
            lock (_gate)
                return [.. _unreadable];
        }
    }

    /// <summary>В папке есть то, чего не видно в списке. Удалить её значит удалить и это.</summary>
    public bool HasUnreadable(string path)
    {
        lock (_gate)
            return Locate(path) is { FolderId: { } id } && Children(id) is not null && Broken(id);
    }

    /// <summary>Дочитать файл до конца. Мешать тем, кто с ним сейчас работает, нельзя, поэтому описатель свой.</summary>
    public bool Reads(SafeNode node, CancellationToken ct = default, Action<long>? progress = null)
    {
        try
        {
            using var file = new SafeFile(new SafeDiskBytes(File.OpenHandle(node.Data, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)), _key);
            var size = new FileInfo(node.Data).Length;
            // Даже у пустого файла есть заголовок, а хвост короче блока остаётся от оборванной записи.
            if (size != SafeFile.SealedLength(SafeFile.PlainLength(size)))
                return false;
            var buffer = new byte[SafeFile.Block * 8];
            for (long at = 0; file.Read(at, buffer) is > 0 and var read; at += read)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Invoke(SafeFile.SealedLength(at + read) - SafeFile.SealedLength(at));
            }

            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <param name="root">Новая или пустая папка.</param>
    /// <exception cref="IOException">В папке уже что-то есть.</exception>
    public static SafeStore Create(string root, string phrase)
    {
        Directory.CreateDirectory(root);
        if (Directory.EnumerateFileSystemEntries(root).Any())
            throw new IOException($"Папка не пуста: {root}");
        var key = SafeKey.Create();
        try
        {
            var config = SafeConfig.Create();
            var store = new SafeStore(root, key, config);
            store.MakePlace(RootId);
            Save(Path.Combine(root, SafeKey.ConfigName), Encoding.ASCII.GetBytes(config.Sign(key)));
            // Последним: без него сейф не сейф, и оборванное создание можно начать сначала.
            Save(Path.Combine(root, SafeKey.FileName), key.Lock(phrase));
            return store;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    /// <returns>null, если фраза не та.</returns>
    /// <exception cref="SafeDamagedException">Файл ключа или настроек испорчен.</exception>
    public static SafeStore? Open(string root, string phrase) =>
        SafeKey.Unlock(File.ReadAllBytes(Path.Combine(root, SafeKey.FileName)), phrase) is { } key ? Open(root, key) : null;

    /// <param name="key">Переходит к сейфу.</param>
    public static SafeStore Open(string root, SafeKey key)
    {
        try
        {
            return new(root, key, SafeConfig.Read(File.ReadAllText(Path.Combine(root, SafeKey.ConfigName)), key));
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    /// <summary>Стереть с диска всё, что завёл сейф. Чужое, если оно тут есть, остаётся вместе с папкой.</summary>
    public static void Erase(string root)
    {
        // Первым ключ: без него остальное уже не сейф, даже если нас прервут. Саму папку удаляет тот, кто её держит.
        foreach (var file in Directory.GetFiles(root).Where(f => IsOurs(Path.GetFileName(f))))
        {
            File.SetAttributes(file, FileAttributes.Normal);
            File.Delete(file);
        }

        var data = Path.Combine(root, "d");
        if (Directory.Exists(data))
        {
            // Папки «только чтение» Windows не удаляет.
            foreach (var entry in Directory.EnumerateFileSystemEntries(data, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
            {
                if (File.GetAttributes(entry) is var was && was.HasFlag(FileAttributes.ReadOnly))
                    File.SetAttributes(entry, was & ~FileAttributes.ReadOnly);
            }
        }

        if (Directory.Exists(data))
            Directory.Delete(data, recursive: true);
    }

    /// <summary>
    /// Не осталось ни одного файла. Смотрим по диску, а не по дереву: папку, на которую пропала ссылка, в дереве не видно, а
    /// файлы в ней целы. Корзину сейфа за файлы не считаем, человек их уже удалил.
    /// </summary>
    public bool IsEmpty()
    {
        lock (_gate)
        {
            var bins = new List<string>();
            var folders = new Stack<SafeNode>(Children(RootId).Values.Where(n => n.IsFolder && n.Name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase)));
            while (folders.TryPop(out var folder))
            {
                bins.Add(Path.GetFullPath(Place(folder.FolderId!)) + '\\');
                foreach (var inside in Children(folder.FolderId!).Values.Where(n => n.IsFolder))
                    folders.Push(inside);
            }

            return !Directory.EnumerateFiles(Path.GetFullPath(Path.Combine(_root, "d")), "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false })
                .Any(f => Path.GetFileName(f) is not (SafeNames.BackupFile or SafeNames.FolderFile or SafeNames.NameFile) && !bins.Any(b => f.StartsWith(b, StringComparison.OrdinalIgnoreCase)));
        }
    }

    // Рядом с ключом лежат его запасные копии с тем же началом имени.
    private static bool IsOurs(string name) => name.Equals(SafeInfo.ReadMe, StringComparison.OrdinalIgnoreCase)
        || name.StartsWith(SafeKey.FileName, StringComparison.OrdinalIgnoreCase) || name.StartsWith(SafeKey.ConfigName, StringComparison.OrdinalIgnoreCase);

    /// <param name="path">Через «\», без «\» в начале; корень это пустая строка.</param>
    public SafeNode? Find(string path)
    {
        lock (_gate)
            return Locate(path);
    }

    /// <exception cref="DirectoryNotFoundException">Нет такой папки.</exception>
    public IReadOnlyList<SafeNode> List(string path)
    {
        lock (_gate)
            return [.. Children(FolderAt(path)).Values];
    }

    /// <summary>Где на диске лежат даты и атрибуты: у файла сам файл, у папки место с её содержимым.</summary>
    public string DiskOf(SafeNode node) => node.FolderId is not { } id ? node.Data : id == RootId ? _root : Place(id);

    /// <summary>Место с содержимым корня: у него, в отличие от других папок, оно не совпадает с <see cref="DiskOf"/>.</summary>
    public string RootPlace => Place(RootId);

    /// <summary>Открыть содержимое. Второй раз тот же файл не открывать, см. <see cref="SafeFile"/>.</summary>
    public SafeFile OpenFile(SafeNode file, bool write) => OpenFile(file, write, out _);

    /// <param name="handle">Файл на диске, чтобы менять ему даты: через другой описатель Windows их потом перепишет.</param>
    public SafeFile OpenFile(SafeNode file, bool write, out SafeFileHandle handle)
    {
        handle = File.OpenHandle(file.Data, FileMode.Open, write ? FileAccess.ReadWrite : FileAccess.Read, FileShare.Read | FileShare.Delete);
        try
        {
            return new(new SafeDiskBytes(handle), _key);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public SafeNode CreateFile(string path)
    {
        lock (_gate)
        {
            var (folder, name) = Free(path);
            var (cipher, data) = MakeContainer(folder, name, isFolder: false);
            OrUndo(cipher, data, () => File.OpenHandle(data, FileMode.CreateNew, FileAccess.Write).Dispose());

            return Children(folder)[name] = new(name, cipher, data, null);
        }
    }

    public SafeNode CreateFolder(string path)
    {
        lock (_gate)
        {
            var (folder, name) = Free(path);
            var id = Guid.NewGuid().ToString();
            // Сначала место, потом ссылка на него: обрыв оставит лишнюю пустую папку, а не папку, которая не открывается.
            MakePlace(id);
            var (cipher, data) = MakeContainer(folder, name, isFolder: true);
            OrUndo(cipher, data, () => Save(data, Encoding.ASCII.GetBytes(id)));
            _folders[id] = NewList();
            return Children(folder)[name] = new(name, cipher, data, id);
        }
    }

    /// <exception cref="IOException">Папка не пуста.</exception>
    public void Delete(string path)
    {
        lock (_gate)
        {
            var node = Locate(path) ?? throw new FileNotFoundException(null, path);
            if (node.FolderId == RootId)
                throw new IOException("Корень сейфа не удалить");
            if (node.IsFolder && Children(node.FolderId!).Count > 0)
                throw new IOException($"Папка не пуста: {path}");
            if (node.IsFolder && Broken(node.FolderId!))
                throw new IOException($"В папке есть то, что не читается: {path}");
            Remove(node);
            Children(FolderAt(Parent(path))).Remove(node.Name);
            if (node.FolderId is not { } id)
                return;
            _folders.Remove(id);
            var place = Place(id);
            Writable(place);
            Directory.Delete(place, recursive: true);
        }
    }

    /// <summary>Переименовать или перенести. Папка переезжает вместе с содержимым: внутри меняется только ссылка на неё.</summary>
    /// <param name="replace">Заменить файл, если он там уже есть. Папку не заменяем.</param>
    public SafeNode Move(string from, string to, bool replace)
    {
        lock (_gate)
        {
            var node = Locate(from) ?? throw new FileNotFoundException(null, from);
            if (node.FolderId == RootId)
                throw new IOException("Корень сейфа не перенести");
            if (node.IsFolder && (to + '\\').StartsWith(from + '\\', StringComparison.OrdinalIgnoreCase) && to.Length > from.Length)
                throw new IOException("Папку не перенести в неё саму");
            var folder = FolderAt(Parent(to));
            var name = Name(to);
            var old = Locate(to);
            if (old is not null && old != node && (!replace || old.IsFolder || node.IsFolder))
                throw Taken(to);

            var (cipher, data) = MakeContainer(folder, name, node.IsFolder);
            if (!string.Equals(data, node.Data, StringComparison.Ordinal))
            {
                if (File.Exists(data))
                {
                    // На диске это имя занял файл, который в списке назван иначе («A (2).txt»). Заменять просили не его.
                    if (!string.Equals(old?.Data, data, StringComparison.Ordinal))
                        throw Taken(to);
                    Writable(data);
                }

                OrUndo(cipher, data, () => File.Move(node.Data, data, overwrite: true));
                Drop(node);
                // Заменяемый мог лежать под другим именем на диске: «Отчёт.txt» и «отчёт.txt» там разные файлы.
                if (old is not null && old != node && !string.Equals(old.Data, data, StringComparison.Ordinal))
                    Remove(old);
            }

            Children(FolderAt(Parent(from))).Remove(node.Name);
            var list = Children(folder);
            if (old is not null)
                list.Remove(old.Name);
            return list[name] = new(name, cipher, data, node.FolderId);
        }
    }

    private SafeNode? Locate(string path)
    {
        var node = new SafeNode("", "", "", RootId);
        foreach (var part in path.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (node.FolderId is not { } id || !Children(id).TryGetValue(Composed(part), out var next))
                return null;
            node = next;
        }

        return node;
    }

    private string FolderAt(string path) => Locate(path)?.FolderId ?? throw new DirectoryNotFoundException(path);

    private (string Folder, string Name) Free(string path)
    {
        var folder = FolderAt(Parent(path));
        var name = Name(path);
        return Children(folder).ContainsKey(name) ? throw Taken(path) : (folder, name);
    }

    // ERROR_FILE_EXISTS: программа увидит обычное «уже есть».
    private static IOException Taken(string path) => new($"Имя занято: {path}", unchecked((int)0x80070050));

    // Файлы с Мака называют «й» двумя знаками, а в списке он один.
    private static string Composed(string name)
    {
        try
        {
            return name.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            return name;
        }
    }

    private static string Parent(string path) => path.LastIndexOf('\\') is >= 0 and var at ? path[..at] : "";

    private static string Name(string path)
    {
        var name = path[(path.LastIndexOf('\\') + 1)..];
        // Формат хранит имена в этой записи: в список кладём то же, что прочтём с диска.
        return SafeNames.IsAllowed(name) ? name.Normalize(NormalizationForm.FormC) : throw new IOException($"Недопустимое имя: {name}");
    }

    private static Dictionary<string, SafeNode> NewList() => new(StringComparer.OrdinalIgnoreCase);
    private string Place(string id) => Path.Combine(_root, _names.Place(id));
    private bool Broken(string id) => Place(id) is var place && _unreadable.Any(u => u.StartsWith(place + '\\', StringComparison.OrdinalIgnoreCase));

    private Dictionary<string, SafeNode> Children(string id)
    {
        if (_folders.TryGetValue(id, out var list))
            return list;
        list = NewList();
        foreach (var entry in new DirectoryInfo(Place(id)).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0 }))
        {
            if (entry.Name == SafeNames.BackupFile)
                continue;
            if (!TryRead(entry, id, out var node))
            {
                _unreadable.Add(entry.FullName);
                continue;
            }

            // Сейф заполняли там, где «a» и «A» разные файлы. Не прячем ни один.
            var name = node.Name;
            for (var i = 2; list.ContainsKey(name); i++)
                name = $"{Path.GetFileNameWithoutExtension(node.Name)} ({i}){Path.GetExtension(node.Name)}";
            list[name] = node with { Name = name };
        }

        return _folders[id] = list;
    }

    private bool TryRead(FileSystemInfo entry, string folderId, [NotNullWhen(true)] out SafeNode? node)
    {
        node = null;
        try
        {
            var isFolder = entry is DirectoryInfo;
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return false;
            var isLong = isFolder && entry.Name.EndsWith(SafeNames.LongSuffix, StringComparison.Ordinal);
            var cipher = isLong ? File.ReadAllText(Path.Combine(entry.FullName, SafeNames.NameFile)) : entry.Name;
            // Чужое длинное имя подсунули в папку от другого.
            if (isLong && SafeNames.Short(cipher) != entry.Name || _names.Decrypt(cipher, folderId) is not { } name)
                return false;
            var folderFile = Path.Combine(entry.FullName, SafeNames.FolderFile);
            var contentFile = Path.Combine(entry.FullName, SafeNames.ContentFile);
            if (!isFolder)
                node = new(name, entry.FullName, entry.FullName, null);
            else if (File.Exists(folderFile))
                node = ReadId(folderFile) is { } id && Directory.Exists(Place(id)) ? new(name, entry.FullName, folderFile, id) : null;
            else if (isLong && File.Exists(contentFile))
                node = new(name, entry.FullName, contentFile, null);
            return node is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? ReadId(string file)
    {
        if (new FileInfo(file).Length is 0 or > 36)
            return null;
        var id = File.ReadAllText(file);
        return id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ? id : null;
    }

    private void MakePlace(string id)
    {
        var place = Directory.CreateDirectory(Place(id)).FullName;
        // По копии номера имена в этой папке можно расшифровать, даже если пропал dir.c9r.
        using var file = new SafeFile(new SafeDiskBytes(File.OpenHandle(Path.Combine(place, SafeNames.BackupFile), FileMode.Create, FileAccess.ReadWrite)), _key);
        file.Write(0, Encoding.ASCII.GetBytes(id));
        file.Complete();
        file.Flush();
    }

    private (string Cipher, string Data) MakeContainer(string folderId, string name, bool isFolder)
    {
        var cipher = _names.Encrypt(name, folderId);
        var isLong = _names.IsLong(cipher);
        var path = Path.Combine(Place(folderId), isLong ? SafeNames.Short(cipher) : cipher);
        if (!isLong && !isFolder)
            return (path, path);
        Directory.CreateDirectory(path);
        if (isLong)
            Save(Path.Combine(path, SafeNames.NameFile), Encoding.ASCII.GetBytes(cipher));
        return (path, Path.Combine(path, isFolder ? SafeNames.FolderFile : SafeNames.ContentFile));
    }

    // Обёртка без содержимого навсегда осталась бы «нечитаемой».
    private static void OrUndo(string cipher, string data, Action act)
    {
        try
        {
            act();
        }
        catch
        {
            if (cipher != data && !File.Exists(data) && Directory.Exists(cipher))
                Directory.Delete(cipher, recursive: true);
            throw;
        }
    }

    private static void Remove(SafeNode node)
    {
        Writable(node.Data);
        File.Delete(node.Data);
        Drop(node);
    }

    // Можно ли удалять файл «только для чтения», решает тот, кто нас зовёт.
    private static void Writable(string path)
    {
        if (File.GetAttributes(path) is var now && now.HasFlag(FileAttributes.ReadOnly))
            File.SetAttributes(path, now & ~FileAttributes.ReadOnly);
    }

    // Файл с содержимым уже ушёл, осталась его обёртка.
    private static void Drop(SafeNode node)
    {
        if (node.Cipher != node.Data)
            Directory.Delete(node.Cipher, recursive: true);
    }

    // Сразу на диск: потерянный номер папки это потерянная папка.
    private static void Save(string path, ReadOnlySpan<byte> data)
    {
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write);
        file.Write(data);
        file.Flush(flushToDisk: true);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _folders.Clear();
            _key.Dispose();
        }
    }
}
