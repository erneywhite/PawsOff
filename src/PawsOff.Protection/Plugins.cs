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
    // Дальше не ищем: чужая программа могла бы завалить папку файлами и подвесить запуск. Что не успели
    // посмотреть здесь, поймает проверка модулей, когда плагин загрузится.
    private const int MostFiles = 2000, Deepest = 6;

    private readonly HashSet<string> _hashes = new(known.Select(k => k.Hash), StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<KnownModule> Unknown() => folders.Count == 0 ? [] : [.. Unsigned(folders).Where(m => !_hashes.Contains(m.Hash))];

    public bool Knows(SafeFileHandle file) => _hashes.Count > 0 && _hashes.Contains(Hash(file));

    /// <summary>Все плагины без действующей подписи, какие есть в папках.</summary>
    public static IReadOnlyList<KnownModule> Unsigned(IEnumerable<string> folders)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = Deepest, IgnoreInaccessible = true, AttributesToSkip = 0 };
        var found = new List<KnownModule>();
        foreach (var path in folders.Where(Directory.Exists).SelectMany(f => Directory.EnumerateFiles(f, "*.dll", options)).Take(MostFiles))
        {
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
