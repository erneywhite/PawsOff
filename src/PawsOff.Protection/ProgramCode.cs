using System.Buffers.Binary;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using PawsOff.Core;

namespace PawsOff.Protection;

/// <summary>
/// Код программ на Electron лежит рядом с подписанным exe обычными файлами, и подпись их не касается. Подменить их может
/// любая программа, и настоящий exe выполнит чужое. Сверить не с чем, поэтому запоминаем, какими они были.
/// shortcut: запись через отображённый в память файл журнал NTFS может отметить с опозданием; закрыть, если станем держать
/// файлы открытыми сами.
/// </summary>
/// <param name="masks">Пути от папки exe. Первый, без звёздочек: главный файл, его и показываем. «папка\*» берёт всё внутри.</param>
/// <param name="touched">Когда файл или папку меняли последний раз; null, если это неизвестно.</param>
/// <param name="parts">
/// Папки, куда программа докачивает части на ходу. Всё, что лежит прямо в них, запоминаем по отдельности: знакомое меняться
/// не должно, а незнакомое принимаем сами. Подложить свою новую часть вор может, это известно и принято.
/// </param>
internal sealed class ProgramCode(IReadOnlyList<string> masks, Func<SafeFileHandle, DateTime?> touched, IReadOnlyList<string>? parts = null)
{
    private const int MostFiles = 5000;
    private const uint ReadAttributes = 0x80;

    /// <summary>Сколько часть должна пролежать нетронутой, чтобы считать её докачанной.</summary>
    private static readonly TimeSpan Settled = TimeSpan.FromSeconds(30);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, (string Stamp, string Hash)> _last = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long Usn, DateTime? Time)> _times = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="Bad">Из-за чего не пускаем; null, если код знакомый или принят.</param>
    /// <param name="Fresh">Новая версия или новая часть: их надо запомнить.</param>
    internal sealed record Verdict(KnownModule? Bad, IReadOnlyList<KnownModule> Fresh);

    /// <param name="start">Когда запустили процесс: изменённое позже он уже мог прочитать другим.</param>
    /// <param name="version">Версия из подписанного exe.</param>
    public Verdict Check(string exe, DateTime? start, IReadOnlyList<KnownModule> known, Version? version)
    {
        var now = Look(exe, start);
        if (now.Hash.Length == 0)
            return new(now, []);
        var fresh = new List<KnownModule>();
        var mine = known.Where(k => k.IsCode && !k.IsPart).ToArray();
        if (!mine.Any(k => k.Hash == now.Hash))
        {
            // Прежний exe в папке с большим номером новой версией не считаем: подписан он честно, а номер внутри него старый.
            if (mine.Any(k => k.Path.Equals(now.Path, StringComparison.OrdinalIgnoreCase))
                || mine.Length > 0 && !(version is not null && Same(version, VersionOf(now.Path)) && mine.All(k => VersionOf(k.Path) is { } old && old < version)))
                return new(now, []);
            fresh.Add(now);
        }

        foreach (var (path, hash, changed) in Parts(exe))
        {
            var same = known.Where(k => k.IsPart && k.Path.Equals(path, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (same.Length == 0)
            {
                // Ссылка: куда она ведёт, поменяют потом, и мы этого не увидим.
                if (hash is null)
                    return new(new(path, ""), []);
                // Ещё качается. Запомним на следующей проверке.
                if (hash.Length > 0 && (changed is null || DateTime.UtcNow - changed > Settled))
                    fresh.Add(new(path, hash) { Since = DateTime.UtcNow });
                continue;
            }

            // Докачали уже после запуска и тогда же запомнили: это не подмена. Меняли позже: пусть перезапустят программу.
            if (start is not null && changed > start && !same.Any(k => k.Hash == hash && k.Since >= changed))
                return new(new(path, ""), []);
            if (!same.Any(k => k.Hash == hash))
                return new(new(path, hash ?? ""), []);
        }

        return new(null, fresh);
    }

    /// <summary>Всё, что есть сейчас: для первого знакомства, пока программа закрыта.</summary>
    public IReadOnlyList<KnownModule> All(string exe) => Look(exe) is { Hash.Length: > 0 } main
        ? [main, .. Parts(exe).Where(p => p.Hash is { Length: > 0 }).Select(p => new KnownModule(p.Path, p.Hash!) { Since = DateTime.UtcNow })] : [];

    private static bool Same(Version a, Version? b) => b is not null && Full(a) == Full(b);

    private static Version Full(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));

    /// <summary>Версия из имени папки: app-1.2.3.</summary>
    internal static Version? VersionOf(string path) => Enumerable.Reverse(path.Split('\\'))
        .Select(p => p[(p.LastIndexOf('-') + 1)..]).Select(p => Version.TryParse(p, out var v) ? Full(v) : null).FirstOrDefault(v => v is not null);

    /// <returns>Хеш всех файлов сразу; пустой, если поручиться за них нельзя.</returns>
    public KnownModule Look(string exe, DateTime? start = null)
    {
        var folder = Path.GetDirectoryName(exe)!;
        var main = Path.Combine(folder, masks[0]);
        var entries = Quiet(() => Entries(folder, masks));
        if (entries is null || !entries.Any(e => e.Path.Equals(main, StringComparison.OrdinalIgnoreCase)))
            return new(main, "");
        var (hash, changed) = Read(folder, entries);
        return new(main, start is not null && changed > start ? "" : hash);
    }

    // Hash: null для ссылок, пустой, если часть не прочиталась.
    private IEnumerable<(string Path, string? Hash, DateTime? Changed)> Parts(string exe)
    {
        foreach (var place in (parts ?? []).Select(p => Path.Combine(Path.GetDirectoryName(exe)!, p)).Where(Directory.Exists))
        {
            if (Quiet(() => (File.GetAttributes(place) & FileAttributes.ReparsePoint) == 0 ? Directory.GetFileSystemEntries(place) : null) is not { } inside)
            {
                yield return (place + '\\', null, null);
                continue;
            }

            foreach (var part in inside.Order(StringComparer.OrdinalIgnoreCase))
            {
                var link = false;
                var entries = Quiet(() =>
                {
                    var attributes = File.GetAttributes(part);
                    link = (attributes & FileAttributes.ReparsePoint) != 0;
                    return link ? null : (attributes & FileAttributes.Directory) == 0 ? [(part, false)] : Entries(part, ["*"], () => link = true)
                        // Модули Discord пишут свои журналы к себе же. Исполнить журнал может только правка соседнего файла, а его мы сверяем.
                        ?.Where(e => e.IsFolder || !e.Path.EndsWith(".log", StringComparison.OrdinalIgnoreCase)).ToList();
                });
                var (hash, changed) = entries is null ? (link ? null : "", null) : Read(part, entries);
                yield return (part + '\\', hash, changed);
            }
        }
    }

    private static T? Quiet<T>(Func<T?> read) where T : class
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <returns>Общий хеш, пустой, если что-то не открылось, и когда здесь меняли последний раз.</returns>
    private (string Hash, DateTime? Changed) Read(string folder, List<(string Path, bool IsFolder)> entries)
    {
        var open = new List<(string Name, SafeFileHandle File)>();
        DateTime? changed = null;
        try
        {
            lock (_gate)
            {
                var stamp = new StringBuilder();
                var counted = true;
                var whole = true;
                foreach (var (path, isFolder) in entries)
                {
                    // Без разрешения на запись: пока считаем, файл не изменят, а кто уже открыл его на запись, тот помешает открыть нам.
                    var file = Native.CreateFile(path, isFolder ? ReadAttributes : Native.GenericRead, isFolder ? Native.ShareAll : Native.ShareRead | Native.ShareDelete,
                        IntPtr.Zero, Native.OpenExisting, isFolder ? Native.BackupSemantics : 0, IntPtr.Zero);
                    if (!isFolder)
                        open.Add((path[Math.Min(folder.Length + 1, path.Length)..], file));
                    using var directory = isFolder ? file : null;
                    if (file.IsInvalid)
                    {
                        whole = false;
                        break;
                    }

                    var usn = ChangeJournal.Last(file);
                    // Файлов у Discord полторы тысячи: спрашиваем журнал о каждом один раз, пока запись о нём та же.
                    if (usn == 0 || !_times.TryGetValue(path, out var at) || at.Usn != usn)
                        _times[path] = at = (usn, touched(file));
                    if (at.Time is not null && !(changed >= at.Time))
                        changed = at.Time;
                    counted &= usn > 0;
                    stamp.Append(path).Append('|').Append(usn).Append('\n');
                }

                if (!whole)
                    return ("", changed);
                // У Electron с десяток процессов, и каждый проверяем: без этого папку в сотню мегабайт читали бы десять раз.
                if (counted && _last.TryGetValue(folder, out var last) && last.Stamp == stamp.ToString())
                    return (last.Hash, changed);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[1024 * 1024];
                Span<byte> size = stackalloc byte[8];
                foreach (var (name, file) in open)
                {
                    BinaryPrimitives.WriteInt64LittleEndian(size, RandomAccess.GetLength(file));
                    hash.AppendData(Encoding.UTF8.GetBytes(name.ToLowerInvariant() + '\0'));
                    hash.AppendData(size);
                    for (long at = 0; RandomAccess.Read(file, buffer, at) is > 0 and var read; at += read)
                        hash.AppendData(buffer, 0, read);
                }

                var made = Convert.ToHexString(hash.GetHashAndReset());
                _last[folder] = (stamp.ToString(), made);
                return (made, changed);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ("", changed);
        }
        finally
        {
            open.ForEach(f => f.File.Dispose());
        }
    }

    // null, если внутри ссылка (она ведёт туда, где файлы другие) или файлов слишком много.
    private static List<(string Path, bool IsFolder)>? Entries(string folder, IReadOnlyList<string> masks, Action? link = null)
    {
        var found = new SortedDictionary<string, bool>(StringComparer.OrdinalIgnoreCase) { [folder] = true };
        foreach (var mask in masks)
        {
            var inner = Path.GetDirectoryName(mask)!;
            var place = Path.Combine(folder, inner);
            if (inner.Length > 0 && Directory.Exists(place))
            {
                if ((File.GetAttributes(place) & FileAttributes.ReparsePoint) != 0)
                    return null;
                found[place] = true;
            }

            if (!Directory.Exists(place))
                continue;
            var pattern = Path.GetFileName(mask);
            var all = pattern == "*";
            var entries = new FileSystemEnumerable<(string Path, FileAttributes Attributes)>(place, (ref FileSystemEntry e) => (e.ToFullPath(), e.Attributes),
                new EnumerationOptions { RecurseSubdirectories = all, AttributesToSkip = 0, IgnoreInaccessible = false })
            {
                ShouldRecursePredicate = (ref FileSystemEntry e) => (e.Attributes & FileAttributes.ReparsePoint) == 0,
                ShouldIncludePredicate = (ref FileSystemEntry e) => all || !e.IsDirectory && FileSystemName.MatchesSimpleExpression(pattern, e.FileName),
            };
            foreach (var (path, attributes) in entries)
            {
                if ((attributes & FileAttributes.ReparsePoint) != 0 || found.Count > MostFiles)
                {
                    link?.Invoke();
                    return null;
                }

                found[path] = (attributes & FileAttributes.Directory) != 0;
            }
        }

        return [.. found.Select(f => (f.Key, f.Value))];
    }
}

/// <summary>
/// Журнал изменений NTFS. Время в самом файле подделает кто угодно, а сюда пишет только Windows: и запись, и подмену
/// переименованием, и правку времени.
/// </summary>
internal static class ChangeJournal
{
    private const uint ReadFileUsn = 0x900EB, QueryJournal = 0x900F4, ReadJournal = 0x900BB;
    private const int UsnAt = 24, TimeAt = 32;

    /// <summary>Номер последней записи о файле; 0, если журнала нет.</summary>
    public static long Last(SafeFileHandle file)
    {
        var record = new byte[1024];
        return Native.DeviceIoControl(file, ReadFileUsn, null, 0, record, record.Length, out var got, IntPtr.Zero) && got >= UsnAt + 8 && BitConverter.ToInt16(record, 4) == 2
            ? BitConverter.ToInt64(record, UsnAt) : 0;
    }

    /// <summary>Когда файл меняли последний раз. null: запись уже вытеснили новые, значит, давно, или журнала на диске нет.</summary>
    public static DateTime? Touched(SafeFileHandle file)
    {
        if (Last(file) is not (> 0 and var usn))
            return null;
        var name = new StringBuilder(32768);
        Native.GetFinalPathNameByHandle(file, name, name.Capacity, 0);
        if (name.ToString() is not { Length: > 6 } path || !path.StartsWith(@"\\?\", StringComparison.Ordinal) || path[5] != ':')
            return null;
        using var volume = Native.CreateFile(@"\\.\" + path[4..6], Native.GenericRead, Native.ShareAll, IntPtr.Zero, Native.OpenExisting, 0, IntPtr.Zero);
        var journal = new byte[256];
        if (volume.IsInvalid || !Native.DeviceIoControl(volume, QueryJournal, null, 0, journal, journal.Length, out _, IntPtr.Zero) || usn < BitConverter.ToInt64(journal, 8))
            return null;
        // С какой записи, какие причины (все), и номер журнала.
        var ask = new byte[40];
        BitConverter.TryWriteBytes(ask.AsSpan(0), usn);
        BitConverter.TryWriteBytes(ask.AsSpan(8), uint.MaxValue);
        journal.AsSpan(0, 8).CopyTo(ask.AsSpan(32));
        var records = new byte[4096];
        return Native.DeviceIoControl(volume, ReadJournal, ask, ask.Length, records, records.Length, out var read, IntPtr.Zero)
            && read >= 8 + TimeAt + 8 && BitConverter.ToInt64(records, 8 + UsnAt) == usn
                ? DateTime.FromFileTimeUtc(BitConverter.ToInt64(records, 8 + TimeAt)) : null;
    }
}
