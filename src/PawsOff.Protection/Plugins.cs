using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using PawsOff.Core;

namespace PawsOff.Protection;

/// <summary>
/// Плагины работают внутри программы и видят всё, что видит она, а положить свой в общую папку плагинов
/// может кто угодно. С подписью пускаем, без подписи только те, которые человек уже признал своими.
/// </summary>
internal sealed class Plugins(IReadOnlyList<string> folders, IReadOnlyList<KnownModule> known)
{
    // Чужая программа могла бы завалить папку файлами: спрятать среди них свой или подвесить запуск. Если всего
    // слишком много, не гадаем, а не пускаем: пустой хеш ни с чем не совпадёт.
    private const int MostFiles = 1000, Deepest = 6;
    private const long MostBytes = 1L << 30;

    private readonly HashSet<string> _hashes = new(known.Select(k => k.Hash).Where(h => h.Length > 0), StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<KnownModule> Unknown() => folders.Count == 0 ? [] : [.. Unsigned(folders).Where(m => !_hashes.Contains(m.Hash))];

    public bool Knows(SafeFileHandle file) => _hashes.Count > 0 && _hashes.Contains(Hash(file));

    /// <summary>Все плагины без действующей подписи, какие есть в папках.</summary>
    public static IReadOnlyList<KnownModule> Unsigned(IEnumerable<string> folders)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = Deepest, IgnoreInaccessible = true, AttributesToSkip = 0 };
        var found = new List<KnownModule>();
        var (files, bytes) = (0, 0L);
        foreach (var path in folders.Where(Directory.Exists).SelectMany(f => Directory.EnumerateFiles(f, "*.dll", options)))
        {
            if (++files > MostFiles || (bytes += new FileInfo(path).Length) > MostBytes)
            {
                found.Add(new(path, ""));
                break;
            }

            // Чтение без разрешения на запись: файл не подменят между проверкой подписи и хешем.
            using var file = Native.CreateFile(path, Native.GenericRead, Native.ShareRead | Native.ShareDelete, IntPtr.Zero, Native.OpenExisting, 0, IntPtr.Zero);
            // Не открылся, значит, и проверить нельзя. Пустой хеш ни с чем не совпадёт.
            if (file.IsInvalid)
                found.Add(new(path, ""));
            else if (Signatures.Embedded(file, path, out _) != 0)
                found.Add(new(path, Hash(file)));
        }

        return found;
    }

    private static string Hash(SafeFileHandle file)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        for (long at = 0; RandomAccess.Read(file, buffer, at) is > 0 and var read; at += read)
            hash.AppendData(buffer, 0, read);
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
