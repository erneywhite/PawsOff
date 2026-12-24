using System.IO.Enumeration;

namespace PawsOff.Core;

/// <summary>
/// Программы вроде Discord после обновления живут в новой папке: app-1.0.1, app-1.0.2. Маска узнаёт их все.
/// Папки эти доступны на запись любой программе, поэтому сама по себе маска ничего не доказывает: нужна ещё подпись.
/// </summary>
public static class ExeMask
{
    /// <param name="exe">Найденный файл программы.</param>
    /// <param name="templates">Пути из каталога, со звёздочкой вместо версии.</param>
    /// <returns>Маски рядом с этим файлом; пусто, если он лежит не по каталогу.</returns>
    public static IReadOnlyList<string> For(string exe, IEnumerable<string> templates)
    {
        var path = exe.Split('\\');
        var masks = new List<string>();
        foreach (var parts in templates.Select(t => t.Split('\\')))
        {
            var star = Array.FindIndex(parts, p => p.Contains('*'));
            // Звёздочка в имени файла пустила бы к данным любую программу того же издателя.
            if (star < 0 || star == parts.Length - 1 || parts[^1].Contains('*') || path.Length - (parts.Length - star) is not (> 1 and var head))
                continue;
            masks.Add(string.Join('\\', path[..head].Concat(parts[star..])));
        }

        return masks.Any(m => Matches(m, exe)) ? masks : [];
    }

    private static readonly string[] Common = [.. new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
        .Select(f => Environment.GetFolderPath(f) + "\\")];

    /// <summary>
    /// В Program Files файлы меняет только администратор, если не выключен UAC. Папки Windows здесь нет: в C:\Windows\Tasks
    /// и ещё в нескольких местах пишет кто угодно.
    /// </summary>
    public static bool IsForAll(string path) => Common.Any(c => path.StartsWith(c, StringComparison.OrdinalIgnoreCase));

    /// <summary>Точные пути помощников: у OBS встроенный браузер это отдельный exe.</summary>
    public static IReadOnlyList<string> Helpers(string exe, IEnumerable<string> helpers) =>
        Path.GetDirectoryName(exe) is { } folder ? [.. helpers.Select(h => Path.GetFullPath(h, folder))] : [];

    public static bool Matches(string mask, string path)
    {
        var (left, right) = (mask.Split('\\'), path.Split('\\'));
        return left.Length == right.Length && left.Zip(right).All(p => p.First.Contains('*')
            ? FileSystemName.MatchesSimpleExpression(p.First, p.Second)
            : p.First.Equals(p.Second, StringComparison.OrdinalIgnoreCase));
    }
}
