using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PawsOff.App;

public enum SafeRescueState { Saved, Nothing, Full, Failed }

/// <param name="Copy">Что вышло; null, если спасать нечего.</param>
/// <param name="Read">Сколько байт прочиталось из <paramref name="Total"/>.</param>
public sealed record SafeRescueResult(SafeRescueState State, string? Copy = null, long Read = 0, long Total = 0);

/// <summary>
/// Испорченный файл сейфа. Кусок с ошибкой не вернуть: шифр не отдаёт того, что не сошлось. Но куски независимы, и всё остальное
/// можно собрать в новый файл рядом. На месте потерянного нули, чтобы остальное не сдвинулось.
/// </summary>
public sealed class SafeRescue
{
    /// <summary>Кусок, который шифруется целиком.</summary>
    public const int Block = 32 * 1024;
    private const int BadData = unchecked((int)0x80070017), DiskFull = unchecked((int)0x80070070), HandleDiskFull = unchecked((int)0x80070027);
    // FILE_FLAG_NO_BUFFERING: читать можно только целыми страницами в память с ровного адреса.
    private const int NoBuffering = 0x20000000, Page = 4096;
    private long _done, _total;

    /// <summary>Доля от 0 до 1. Читают из другого потока.</summary>
    public double Part => Interlocked.Read(ref _total) is > 0 and var total ? Math.Min(1, Interlocked.Read(ref _done) / (double)total) : 0;

    /// <summary>Не читаются именно данные. Остальные ошибки (сейф закрылся, диск пропал) значат, что судить о файле нельзя.</summary>
    public static bool IsBad(IOException ex) => ex.HResult == BadData;

    /// <param name="word">Чем пометить имя: «отчёт (спасённое).txt».</param>
    public SafeRescueResult Run(string path, string word, CancellationToken ct = default)
    {
        string? copy = null;
        try
        {
            // Мимо кэша Windows: в него файл попадает порциями больше нашего куска, и ошибка в одном губила бы соседний.
            using var source = File.OpenHandle(path, options: (FileOptions)NoBuffering);
            var length = RandomAccess.GetLength(source);
            (_done, _total) = (0, length);
            var name = $"{Path.GetFileNameWithoutExtension(path)} ({word}){Path.GetExtension(path)}";
            var free = SafeMover.Free(Path.GetDirectoryName(path)!, name);
            long read, end;
            using (var target = File.OpenHandle(free, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                copy = free;
                (read, end) = Collect((at, buffer) => RandomAccess.Read(source, buffer, at), length, (at, data) => RandomAccess.Write(target, data, at), ct);
                // Потерянный хвост не нужен и нулями.
                RandomAccess.SetLength(target, end);
                RandomAccess.FlushToDisk(target);
            }

            if (read == 0)
            {
                File.Delete(copy);
                return new(SafeRescueState.Nothing, Total: length);
            }

            File.SetLastWriteTimeUtc(copy, File.GetLastWriteTimeUtc(path));
            return new(SafeRescueState.Saved, copy, read, length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            Quietly(copy);
            return new(ex switch
            {
                IOException bad when IsBad(bad) => SafeRescueState.Nothing,
                { HResult: DiskFull or HandleDiskFull } => SafeRescueState.Full,
                _ => SafeRescueState.Failed,
            });
        }
    }

    public delegate int ReadAt(long at, Span<byte> buffer);
    public delegate void WriteAt(long at, ReadOnlySpan<byte> data);

    /// <returns>Сколько прочитали и где кончается последний целый кусок.</returns>
    public (long Read, long End) Collect(ReadAt read, long length, WriteAt write, CancellationToken ct = default)
    {
        var memory = GC.AllocateUninitializedArray<byte>(Block + Page, pinned: true);
        var buffer = memory.AsSpan((int)(Page - Marshal.UnsafeAddrOfPinnedArrayElement(memory, 0) % Page), Block);
        long good = 0, end = 0;
        for (long at = 0; at < length; at += Block)
        {
            ct.ThrowIfCancellationRequested();
            var size = (int)Math.Min(Block, length - at);
            try
            {
                var got = 0;
                while (got < size && read(at + got, buffer[got..]) is > 0 and var more)
                    got += more;
                if (got < size)
                    throw new IOException("Файл кончился раньше", BadData);
                write(at, buffer[..size]);
                (good, end) = (good + size, at + size);
            }
            catch (IOException ex) when (IsBad(ex))
            {
                // Дыру в файле сейф сам отдаёт нулями.
            }

            Interlocked.Add(ref _done, size);
        }

        return (good, end);
    }

    /// <summary>Удалить насовсем, но только то, что и сейчас не читается: файл могли уже заменить целым.</summary>
    /// <returns>false: остался на месте.</returns>
    public bool Delete(string path, CancellationToken ct = default)
    {
        try
        {
            // Закрытый сейф отвечает отказом, и это не значит, что файла нет.
            File.GetAttributes(path);
            if (Reads(path, ct))
                return false;
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return false;
        }
    }

    private bool Reads(string path, CancellationToken ct)
    {
        try
        {
            using SafeFileHandle file = File.OpenHandle(path);
            var length = RandomAccess.GetLength(file);
            (_done, _total) = (0, length);
            var buffer = new byte[Block];
            for (long at = 0; at < length;)
            {
                ct.ThrowIfCancellationRequested();
                var got = RandomAccess.Read(file, buffer, at);
                if (got == 0)
                    return false;
                at += got;
                Interlocked.Add(ref _done, got);
            }

            return true;
        }
        catch (IOException ex) when (IsBad(ex))
        {
            return false;
        }
    }

    private static void Quietly(string? copy)
    {
        try
        {
            if (copy is not null)
                File.Delete(copy);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Сейф закрылся: недописанное найдёт его собственная проверка.
        }
    }
}
