using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using PawsOff.Core.Safe;

namespace PawsOff.App;

/// <summary>Почему файл остался на прежнем месте.</summary>
public enum SafeMoveTrouble
{
    Busy, Denied, Gone, Unread, Mismatch, Name, System,
    /// <summary>Символическая ссылка или соединение: содержимое лежит не здесь.</summary>
    Link,
    /// <summary>Жёсткая ссылка: удалим это имя, а содержимое останется под другим.</summary>
    Twin,
    /// <summary>Дополнительные потоки NTFS, том сейфа их не хранит.</summary>
    Streams,
}

/// <summary>Почему остановились, не дойдя до конца.</summary>
public enum SafeMoveStop { None, Asked, Full, Safe }

public sealed record SafeMoveProblem(string Path, SafeMoveTrouble Kind);

/// <param name="Files">Сколько файлов переехало.</param>
/// <param name="Gone">Что из выбранного человеком ушло целиком.</param>
public sealed record SafeMoveResult(int Files, IReadOnlyList<string> Gone, IReadOnlyList<SafeMoveProblem> Problems, SafeMoveStop Stop);

/// <summary>
/// Переносит файлы в открытый сейф. Каждый файл всё время целиком лежит хотя бы в одном месте: копируем, сбрасываем на
/// диск, читаем копию заново, сверяем и только тогда удаляем исходник, насовсем. Исходник держим открытым от начала до
/// удаления: ни дописать, ни подменить его за это время нельзя.
/// </summary>
/// <param name="target">Папка внутри сейфа, а в обратную сторону обычная.</param>
/// <param name="back">
/// Из сейфа. Папки сливаем с тем, что уже лежит на месте: после обрыва достаточно начать снова, перенесённого в сейфе уже нет.
/// Недописанную копию человек принял бы за свой файл, поэтому до сверки она лежит под именем <see cref="Part"/>.
/// </param>
public sealed class SafeMover(string target, bool back = false)
{
    // shortcut: мелочи вроде пометки «скачано из интернета» теряем молча; переделать, если том научится хранить потоки.
    private const long SmallStreams = 4096;
    /// <summary>Одно на папку: оставшееся после обрыва перепишет следующая попытка.</summary>
    public const string Part = "~pawsoff.part";
    private readonly byte[] _buffer = new byte[1 << 20];
    private readonly List<SafeMoveProblem> _problems = [];
    private long _passed;
    private int _files;
    // Копию завели мы: чужой файл с тем же именем за собой не уберём.
    private bool _mine;

    /// <summary>Для тестов: копия готова, но ещё не сверена.</summary>
    public Action<string>? Copied { get; init; }

    /// <summary>Прочитано байт: каждый файл читаем дважды, исходник и копию. Можно смотреть из другого потока.</summary>
    public long Passed => Interlocked.Read(ref _passed);
    public string Current { get; private set; } = "";

    private sealed class TargetException(SafeMoveStop stop) : Exception
    {
        public SafeMoveStop Stop => stop;
    }

    public SafeMoveResult Run(IReadOnlyList<string> sources, CancellationToken ct = default)
    {
        var gone = new List<string>();
        var stop = SafeMoveStop.None;
        try
        {
            foreach (var source in sources)
            {
                ct.ThrowIfCancellationRequested();
                if (Move(source, OnTarget(() => back ? Path.Combine(target, Path.GetFileName(source)) : Free(target, Path.GetFileName(source))), ct))
                    gone.Add(source);
            }
        }
        catch (OperationCanceledException)
        {
            stop = SafeMoveStop.Asked;
        }
        catch (TargetException ex)
        {
            stop = ex.Stop;
        }

        return new(_files, gone, _problems, stop);
    }

    /// <summary>Свободное имя: «отчёт.txt», «отчёт (2).txt».</summary>
    public static string Free(string folder, string name)
    {
        var free = Path.Combine(folder, name);
        for (var i = 2; Path.Exists(free); i++)
            free = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}");
        return free;
    }

    // true: по старому пути ничего не осталось.
    private bool Move(string from, string to, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Current = Path.GetFileName(from);
        if (!SafeNames.IsAllowed(Path.GetFileName(to)))
            return Fail(from, SafeMoveTrouble.Name);
        try
        {
            var attributes = File.GetAttributes(from);
            var isFolder = attributes.HasFlag(FileAttributes.Directory);
            if ((isFolder ? new DirectoryInfo(from) : (FileSystemInfo)new FileInfo(from)).LinkTarget is not null)
                return Fail(from, SafeMoveTrouble.Link);
            return isFolder ? MoveFolder(from, to, attributes, ct) : MoveFile(from, to, attributes, ct);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Fail(from, SafeMoveTrouble.Gone);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail(from, SafeMoveTrouble.Denied);
        }
    }

    private bool Fail(string path, SafeMoveTrouble kind)
    {
        _problems.Add(new(path, kind));
        return false;
    }

    private bool MoveFolder(string from, string to, FileAttributes attributes, CancellationToken ct)
    {
        // Сначала список: не прочитали его, и пустую папку в сейфе не заводим.
        var inside = Directory.GetFileSystemEntries(from);
        if (back && File.Exists(to))
            to = Free(Path.GetDirectoryName(to)!, Path.GetFileName(to));
        OnTarget(() => Directory.CreateDirectory(to));
        var all = true;
        try
        {
            foreach (var path in inside)
                all &= Move(path, Path.Combine(to, Path.GetFileName(path)), ct);
        }
        finally
        {
            // Ни один файл не переехал: пустая копия ни к чему.
            if (inside.Length > 0)
                Quietly(() => Directory.Delete(to));
        }

        if (!all)
            return false;
        Quietly(() => File.SetAttributes(to, attributes));
        try
        {
            if (attributes.HasFlag(FileAttributes.ReadOnly))
                File.SetAttributes(from, attributes & ~FileAttributes.ReadOnly);
            // Только пустую: пока мы переносили, в неё могли положить новое.
            Directory.Delete(from);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail(from, SafeMoveTrouble.Busy);
        }
    }

    private bool MoveFile(string from, string to, FileAttributes attributes, CancellationToken ct)
    {
        using var source = CreateFileW(Long(from), GenericRead | Delete, ShareRead, IntPtr.Zero, OpenExisting, Sequential, IntPtr.Zero);
        if (source.IsInvalid)
            return Fail(from, Marshal.GetLastPInvokeError() switch
            {
                32 or 33 => SafeMoveTrouble.Busy,
                2 or 3 => SafeMoveTrouble.Gone,
                _ => SafeMoveTrouble.Denied,
            });
        if (GetFileInformationByHandle(source, out var info) && info.Links > 1)
            return Fail(from, SafeMoveTrouble.Twin);
        if (StreamsOf(from) > SmallStreams)
            return Fail(from, SafeMoveTrouble.Streams);

        if (back && Path.Exists(to))
        {
            // Прошлый раз прервали между копией и удалением: второй такой же файл не нужен.
            if (IsSame(source, to, ct))
            {
                if (!Remove(source, from, attributes))
                    return Fail(from, SafeMoveTrouble.Denied);
                _files++;
                return true;
            }

            to = Free(Path.GetDirectoryName(to)!, Path.GetFileName(to));
        }

        var ready = to;
        if (back)
            to = Path.Combine(Path.GetDirectoryName(to)!, Part);
        (_mine, var kept) = (false, false);
        try
        {
            byte[] was;
            try
            {
                was = Copy(source, to, ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Fail(from, SafeMoveTrouble.Unread);
            }

            Copied?.Invoke(to);
            // Копию уже закрыли, и том отдаёт её заново: расшифрованной с диска.
            var now = OnTarget(() =>
            {
                using var copy = File.OpenHandle(to, options: FileOptions.SequentialScan);
                return Read(copy, null, ct);
            });
            if (!was.AsSpan().SequenceEqual(now))
                return Fail(from, SafeMoveTrouble.Mismatch);
            if (back)
            {
                OnTarget(() => File.Move(to, ready));
                to = ready;
                // Новое имя должно пережить отключение питания раньше, чем исчезнет исходник.
                OnTarget(() =>
                {
                    using var named = File.OpenHandle(ready, access: FileAccess.ReadWrite);
                    RandomAccess.FlushToDisk(named);
                });
            }

            if (!Remove(source, from, attributes))
                return Fail(from, SafeMoveTrouble.Denied);
            kept = true;
        }
        finally
        {
            // Исходник остался, значит, копия лишняя.
            if (!kept && _mine)
                Quietly(() => File.Delete(to));
        }

        _files++;
        Quietly(() => File.SetAttributes(to, attributes & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive)));
        return true;
    }

    private bool IsSame(SafeFileHandle source, string other, CancellationToken ct)
    {
        try
        {
            if (Directory.Exists(other))
                return false;
            using var file = File.OpenHandle(other, options: FileOptions.SequentialScan);
            return RandomAccess.GetLength(file) == RandomAccess.GetLength(source) && Read(source, null, ct).AsSpan().SequenceEqual(Read(file, null, ct));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private byte[] Copy(SafeFileHandle source, string to, CancellationToken ct)
    {
        var length = RandomAccess.GetLength(source);
        using var copy = OnTarget(() => File.OpenHandle(to, back ? FileMode.Create : FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None));
        _mine = true;
        OnTarget(() => RandomAccess.SetLength(copy, length));
        byte[] hash;
        try
        {
            hash = Read(source, (at, data) => OnTarget(() => RandomAccess.Write(copy, _buffer.AsSpan(0, data), at)), ct);
        }
        catch
        {
            // Иначе том, закрывая файл, долго дописывал бы нулями то, что мы сейчас удалим.
            Quietly(() => RandomAccess.SetLength(copy, 0));
            throw;
        }

        var (created, written) = (File.GetCreationTimeUtc(source), File.GetLastWriteTimeUtc(source));
        OnTarget(() =>
        {
            File.SetCreationTimeUtc(copy, created);
            File.SetLastWriteTimeUtc(copy, written);
            RandomAccess.FlushToDisk(copy);
        });
        return hash;
    }

    private byte[] Read(SafeFileHandle file, Action<long, int>? then, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (long at = 0; RandomAccess.Read(file, _buffer, at) is > 0 and var read; at += read)
        {
            ct.ThrowIfCancellationRequested();
            hash.AppendData(_buffer, 0, read);
            then?.Invoke(at, read);
            Interlocked.Add(ref _passed, read);
        }

        return hash.GetHashAndReset();
    }

    // Через тот же описатель: по пути к этому времени мог бы лежать другой файл.
    private static bool Remove(SafeFileHandle source, string path, FileAttributes attributes)
    {
        var flags = 0x1 | 0x2 | 0x10; // удалить, сразу убрать имя, «только чтение» не помеха
        if (SetFileInformationByHandle(source, 21, ref flags, sizeof(int)))
            return true;
        // FAT и сеть так не умеют.
        if (attributes.HasFlag(FileAttributes.ReadOnly))
            Quietly(() => File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly));
        var delete = 1;
        return SetFileInformationByHandle(source, 4, ref delete, sizeof(int));
    }

    private static long StreamsOf(string path)
    {
        long size = 0;
        var search = FindFirstStreamW(Long(path), 0, out var stream, 0);
        if (search == new IntPtr(-1))
            return 0;
        try
        {
            do
            {
                if (stream.Name != "::$DATA")
                    size += stream.Size;
            }
            while (FindNextStreamW(search, out stream));
        }
        finally
        {
            FindClose(search);
        }

        return size;
    }

    private static T OnTarget<T>(Func<T> act)
    {
        try
        {
            return act();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new TargetException((ex.HResult & 0xFFFF) is 112 or 39 ? SafeMoveStop.Full : SafeMoveStop.Safe);
        }
    }

    private static void OnTarget(Action act) => OnTarget(() =>
    {
        act();
        return true;
    });

    private static void Quietly(Action act)
    {
        try
        {
            act();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string Long(string path) => path.StartsWith(@"\\", StringComparison.Ordinal) ? path : @"\\?\" + path;

    /// <summary>То, без чего Windows или программы сломаются, и сам сейф. null, если убирать можно.</summary>
    public static SafeMoveTrouble? Refusal(string path, IEnumerable<string?> own)
    {
        static string Of(Environment.SpecialFolder folder) => Environment.GetFolderPath(folder);
        var profile = Of(Environment.SpecialFolder.UserProfile);
        string?[] untouchable =
        [
            Of(Environment.SpecialFolder.Windows), Of(Environment.SpecialFolder.ProgramFiles), Of(Environment.SpecialFolder.ProgramFilesX86),
            Of(Environment.SpecialFolder.CommonApplicationData), .. own,
        ];
        string?[] whole =
        [
            profile, Path.Combine(profile, "Downloads"), Of(Environment.SpecialFolder.DesktopDirectory), Of(Environment.SpecialFolder.MyDocuments),
            Of(Environment.SpecialFolder.MyPictures), Of(Environment.SpecialFolder.MyMusic), Of(Environment.SpecialFolder.MyVideos),
            Of(Environment.SpecialFolder.ApplicationData), Of(Environment.SpecialFolder.LocalApplicationData), Environment.GetEnvironmentVariable("OneDrive"),
        ];
        return !Path.IsPathFullyQualified(path) || Path.TrimEndingDirectorySeparator(path) == Path.GetPathRoot(path)?.TrimEnd('\\') || Path.GetPathRoot(path) == path
            || untouchable.Any(p => IsUnder(path, p) || IsUnder(p, path)) || whole.Any(p => IsUnder(p, path)) ? SafeMoveTrouble.System : null;
    }

    public static bool IsUnder(string? path, string? folder) => path is { Length: > 0 } && folder is { Length: > 0 }
        && (path.TrimEnd('\\') + '\\').StartsWith(folder.TrimEnd('\\') + '\\', StringComparison.OrdinalIgnoreCase);

    /// <summary>Сколько файлов и байт предстоит перенести. По ссылкам не ходим.</summary>
    public static (int Files, long Bytes) Count(IEnumerable<string> sources, CancellationToken ct = default)
    {
        var (files, bytes) = (0, 0L);
        foreach (var source in sources)
        {
            try
            {
                foreach (var file in Directory.Exists(source)
                    ? new DirectoryInfo(source).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })
                    : [new FileInfo(source)])
                {
                    ct.ThrowIfCancellationRequested();
                    files++;
                    bytes += file.Length;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // О том, что не прочиталось, скажет сам перенос.
            }
        }

        return (files, bytes);
    }

    private const uint GenericRead = 0x80000000, Delete = 0x10000, ShareRead = 1, OpenExisting = 3, Sequential = 0x08000000;

    // Времена там по четыре байта, отсюда Pack.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct FileInformation
    {
        public uint Attributes;
        public long Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StreamData
    {
        public long Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)]
        public string Name;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation info);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, ref int info, int size);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstStreamW(string path, int level, out StreamData data, int flags);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindNextStreamW(IntPtr search, out StreamData data);

    [DllImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(IntPtr search);
}
