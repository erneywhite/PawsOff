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
internal sealed class ProgramCode(IReadOnlyList<string> masks, Func<SafeFileHandle, DateTime?> touched)
{
    private const int MostFiles = 5000;
    private const uint ReadAttributes = 0x80;

    private readonly Lock _gate = new();
    private (string Folder, string Stamp, string Hash) _last;

    /// <param name="Bad">Из-за чего не пускаем; null, если код знакомый или принят.</param>
    /// <param name="Fresh">Новая версия: её надо запомнить.</param>
    internal sealed record Verdict(KnownModule? Bad, KnownModule? Fresh);

    /// <param name="start">Когда запустили процесс: изменённое позже он уже мог прочитать другим.</param>
    /// <param name="version">Версия из подписанного exe.</param>
    public Verdict Check(string exe, DateTime? start, IReadOnlyList<KnownModule> known, Version? version)
    {
        var now = Look(exe, start);
        if (now.Hash.Length == 0)
            return new(now, null);
        var mine = known.Where(k => k.IsCode).ToArray();
        if (mine.Any(k => k.Hash == now.Hash))
            return new(null, null);
        if (mine.Any(k => k.Path.Equals(now.Path, StringComparison.OrdinalIgnoreCase)))
            return new(now, null);
        // Прежний exe в папке с большим номером новой версией не считаем: подписан он честно, а номер внутри него старый.
        var fresh = mine.Length == 0 || version is not null && Same(version, VersionOf(now.Path)) && mine.All(k => VersionOf(k.Path) is { } old && old < version);
        return fresh ? new(null, now) : new(now, null);
    }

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
        var open = new List<(string Name, SafeFileHandle File)>();
        try
        {
            lock (_gate)
            {
                if (Entries(folder) is not { } entries || !entries.Any(e => e.Path.Equals(main, StringComparison.OrdinalIgnoreCase)))
                    return new(main, "");
                var stamp = new StringBuilder();
                var counted = true;
                foreach (var (path, isFolder) in entries)
                {
                    // Без разрешения на запись: пока считаем, файл не изменят, а кто уже открыл его на запись, тот помешает открыть нам.
                    var file = Native.CreateFile(path, isFolder ? ReadAttributes : Native.GenericRead, isFolder ? Native.ShareAll : Native.ShareRead | Native.ShareDelete,
                        IntPtr.Zero, Native.OpenExisting, isFolder ? Native.BackupSemantics : 0, IntPtr.Zero);
                    if (!isFolder)
                        open.Add((path[(folder.Length + 1)..], file));
                    using var directory = isFolder ? file : null;
                    if (file.IsInvalid)
                        return new(main, "");
                    if (start is not null && touched(file) > start)
                        return new(main, "");
                    var usn = ChangeJournal.Last(file);
                    counted &= usn > 0;
                    stamp.Append(path).Append('|').Append(usn).Append('\n');
                }

                // У Electron с десяток процессов, и каждый проверяем: без этого папку в сотню мегабайт читали бы десять раз.
                if (counted && _last.Folder == folder && _last.Stamp == stamp.ToString())
                    return new(main, _last.Hash);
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

                _last = (folder, stamp.ToString(), Convert.ToHexString(hash.GetHashAndReset()));
                return new(main, _last.Hash);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(main, "");
        }
        finally
        {
            open.ForEach(f => f.File.Dispose());
        }
    }

    // null, если внутри ссылка (она ведёт туда, где файлы другие) или файлов слишком много.
    private List<(string Path, bool IsFolder)>? Entries(string folder)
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
                    return null;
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
