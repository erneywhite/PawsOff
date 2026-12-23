using System.IO.Enumeration;
using System.Security;
using System.Text.RegularExpressions;

namespace PawsOff.Core.Catalog;

/// <summary>
/// Папки того пользователя, чей профиль сканируется. Служба работает от SYSTEM, и её собственные
/// переменные окружения показывают не туда, поэтому всё передаётся явно.
/// </summary>
public sealed record ProfileEnvironment
{
    public required string UserProfile { get; init; }
    public required string AppData { get; init; }
    public required string LocalAppData { get; init; }
    public required string ProgramFiles { get; init; }
    public required string ProgramFilesX86 { get; init; }
    public required string ProgramData { get; init; }

    /// <summary>null — путь с незнакомой или пустой переменной, искать по нему нечего.</summary>
    public string? Expand(string template)
    {
        var missing = false;
        var result = Regex.Replace(template, "%([^%]+)%", match =>
        {
            var value = match.Groups[1].Value.ToUpperInvariant() switch
            {
                "USERPROFILE" => UserProfile,
                "APPDATA" => AppData,
                "LOCALAPPDATA" => LocalAppData,
                "PROGRAMFILES" => ProgramFiles,
                "PROGRAMFILES(X86)" => ProgramFilesX86,
                "PROGRAMDATA" => ProgramData,
                _ => "",
            };
            missing |= value.Length == 0;
            return value;
        });
        return missing ? null : result;
    }
}

/// <summary>Программа из каталога, найденная на компьютере.</summary>
public sealed record FoundProgram(CatalogEntry Program, string? ExePath, IReadOnlyList<string> DataPaths, bool Recommended);

/// <summary>Ищет программы из каталога по одним только путям: содержимое файлов не читается.</summary>
public sealed partial class ProgramScanner(IScanFileSystem files, ProfileEnvironment profile)
{
    [GeneratedRegex(@"\d+(\.\d+)+")]
    private static partial Regex VersionInName();

    public IReadOnlyList<FoundProgram> Scan(IEnumerable<CatalogEntry> catalog)
    {
        var found = new List<FoundProgram>();
        foreach (var entry in catalog)
        {
            var exe = entry.Exe.SelectMany(Find).FirstOrDefault(m => !m.IsDirectory).Path;
            var data = entry.Data.SelectMany(Find).Select(m => m.Path)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (exe is not null || data.Count > 0)
                found.Add(new(entry, exe, data, entry.Recommended));
        }

        return found
            .OrderByDescending(f => f.Recommended)
            .ThenBy(f => f.Program.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Все существующие пути под шаблон; из нескольких версий старшая идёт первой.</summary>
    private IEnumerable<(string Path, bool IsDirectory)> Find(string template)
    {
        if (profile.Expand(template) is not { } full || Path.GetPathRoot(full) is not { Length: > 0 } root)
            return [];

        List<(string Path, bool IsDirectory)> current = [(root.TrimEnd('\\', '/'), true)];
        foreach (var segment in full[root.Length..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
        {
            var next = new List<(string, bool)>();
            foreach (var (parent, isDirectory) in current)
            {
                if (!isDirectory)
                    continue;
                foreach (var name in Names(parent, segment))
                {
                    var path = parent + '\\' + name;
                    // Ссылка может увести куда угодно, а сканирует служба с правами SYSTEM.
                    if (Attributes(path) is { } attributes && !attributes.HasFlag(FileAttributes.ReparsePoint))
                        next.Add((path, attributes.HasFlag(FileAttributes.Directory)));
                }
            }

            current = next;
        }

        return current;
    }

    private IEnumerable<string> Names(string directory, string segment)
    {
        if (!segment.Contains('*'))
            return [segment];
        try
        {
            // У корня диска без слэша "C:" значит «текущая папка диска C», а не корень.
            return files.GetNames(directory.EndsWith(':') ? directory + '\\' : directory)
                .Where(name => FileSystemName.MatchesSimpleExpression(segment, name))
                .OrderByDescending(VersionOf)
                .ThenBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (IsAccessProblem(ex))
        {
            return [];
        }
    }

    private FileAttributes? Attributes(string path)
    {
        try
        {
            return files.GetAttributes(path);
        }
        catch (Exception ex) when (IsAccessProblem(ex))
        {
            return null;
        }
    }

    // Сравнивать как строки нельзя: app-1.0.10 оказалась бы младше app-1.0.9.
    private static Version VersionOf(string name) =>
        Version.TryParse(VersionInName().Match(name).Value, out var version) ? version : new Version();

    private static bool IsAccessProblem(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException;
}
