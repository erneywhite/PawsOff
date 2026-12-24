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
    /// <summary>
    /// shortcut: папки AppData считаем стоящими на обычном месте. Перенесённые в другое место через политику
    /// не найдём, переделать, когда такое встретится.
    /// </summary>
    public static ProfileEnvironment For(string profile)
    {
        static string Folder(Environment.SpecialFolder folder) => Environment.GetFolderPath(folder);
        return new()
        {
            UserProfile = profile, AppData = profile + @"\AppData\Roaming", LocalAppData = profile + @"\AppData\Local",
            ProgramFiles = Folder(Environment.SpecialFolder.ProgramFiles), ProgramFilesX86 = Folder(Environment.SpecialFolder.ProgramFilesX86),
            ProgramData = Folder(Environment.SpecialFolder.CommonApplicationData),
        };
    }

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

/// <summary>Откуда узнали, что данные лежат именно здесь.</summary>
public enum FoundBy { UsualPlace, NearProgram, Settings, Guarded, DiskSearch }

public sealed record FoundData(string Path, FoundBy By);

/// <summary>Программа из каталога, найденная на компьютере.</summary>
/// <param name="Unclear">Настройки программы указывают на папку, где её данных нет, или на обычном месте чужая ссылка.</param>
/// <param name="TwoPlaces">Папка с данными есть и на обычном месте, и в другом.</param>
public sealed record FoundProgram(CatalogEntry Program, string? ExePath, IReadOnlyList<FoundData> Data, string? Unclear = null, bool TwoPlaces = false)
{
    /// <summary>Несколько программ разных издателей называют эту папку своей, и кто из них прав, не видно.</summary>
    public IReadOnlyList<string> Rivals { get; init; } = [];

    /// <summary>Программа стоит, но данных входа ещё нет: охранять пока нечего.</summary>
    public bool HasData => Data.Count > 0;

    /// <summary>Сами не решаем: данные и на обычном месте, и в другом, или настройки ведут в никуда.</summary>
    public bool NeedsAnswer => Unclear is not null || TwoPlaces;
}

/// <summary>Программа не из каталога. Known: точно знаем, что воровать в ней нечего.</summary>
/// <param name="Folder">Где стоит; null, если Windows этого не знает.</param>
public sealed record OtherProgram(string Name, string? Publisher, bool Known, string? Folder = null);

public sealed record ScanResult(IReadOnlyList<FoundProgram> Found, IReadOnlyList<OtherProgram> Others);

/// <summary>
/// Ищет программы из каталога и их данные. Файлы с данными входа не открываются: хватает имён,
/// а место профиля берётся из настроек, ярлыков и реестра.
/// </summary>
/// <param name="guarded">Папки, которые уже под охраной: на их месте стоит ссылка, а ссылкам сканер не верит.</param>
public sealed partial class ProgramScanner(
    IScanFileSystem files, ProfileEnvironment profile, IScanSources? sources = null, IReadOnlyCollection<string>? guarded = null)
{
    private readonly IScanSources _sources = sources ?? new NoSources();

    [GeneratedRegex(@"\d+(\.\d+)+")]
    private static partial Regex VersionInName();

    public ScanResult Scan(IReadOnlyList<CatalogEntry> catalog, IReadOnlyList<string>? harmless = null)
    {
        var known = catalog.Select(Look).OfType<FoundProgram>().ToList();
        var found = known.Concat(Forks(catalog, known))
            .OrderBy(f => f.Program.Level)
            .ThenBy(f => f.Program.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var others = _sources.Installed
            .Where(p => !found.Any(f => Same(f, p)))
            .Select(p => new OtherProgram(p.Name, p.Publisher,
                harmless?.Any(h => p.Name.Contains(h, StringComparison.OrdinalIgnoreCase)) == true, p.Folder is { Length: > 0 } folder ? folder : null))
            .DistinctBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p.Known)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new(found, others);
    }

    private IEnumerable<FoundProgram> Forks(IReadOnlyList<CatalogEntry> catalog, IReadOnlyList<FoundProgram> known)
    {
        var families = ProgramCatalog.LoadFamilies();
        return _sources.Browsers.Concat(_sources.Installed.Select(p => p.Icon).OfType<string>()).Concat(_sources.Commands.Select(c => c.Exe))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(e => IsLocal(e) && Attributes(e) is { } a && !a.HasFlag(FileAttributes.Directory) && !known.Any(k => e.Equals(k.ExePath, StringComparison.OrdinalIgnoreCase)))
            .Select(e => (Exe: e, Fork: BrowserFork.Look(e, profile, files, _sources.ReadSettings)))
            .Where(f => f.Fork is not null && !f.Fork.Places.Any(p => BrowserFork.IsTaken(p, catalog, profile)))
            // Один браузер может стоять дважды. Туда, где файлы меняет только администратор, верим больше.
            .GroupBy(f => f.Fork!.Places[0], StringComparer.OrdinalIgnoreCase)
            .Select(g => (Exes: g.Any(f => _sources.IsSafe(f.Exe)) ? g.Where(f => _sources.IsSafe(f.Exe)).Select(f => f.Exe).ToArray() : [.. g.Select(f => f.Exe)], Fork: g.First().Fork!))
            .Select(g => Make(g.Exes, g.Fork)).OfType<FoundProgram>().ToList();

        FoundProgram? Make(string[] exes, Fork fork)
        {
            var exe = exes[0];
            // Кого пускать, под охраной уже решено.
            var closed = guarded is not null && fork.Places.Any(p => guarded.Contains(p, StringComparer.OrdinalIgnoreCase));
            // Записаться в браузеры может кто угодно, и порядок в реестре ничего не доказывает.
            string[] rivals = closed || exes.Select(_sources.Publisher).Distinct().Count() == 1 ? [] : exes;
            var publisher = _sources.Publisher(exe);
            var entry = families.Single(e => e.Id == fork.Family) with
            {
                Name = BrowserFork.NameOf(exe, _sources.ProductName(exe), catalog), Exe = [exe], Publisher = publisher, IsFork = true,
                // Без подписи отличить настоящий файл от подделки нечем, остаётся место, куда пишет только администратор.
                Support = closed || rivals.Length == 0 && (publisher is not null || _sources.IsSafe(exe)) ? SupportState.Ready : SupportState.Planned,
            };
            var looks = fork.Places.Select(p => Look(entry with { Id = ProgramId.OfCopy(fork.Family, p), Data = [p] })).OfType<FoundProgram>().ToArray();
            return (looks.FirstOrDefault(l => l.HasData) ?? looks.FirstOrDefault()) is { } look ? look with { Rivals = rivals } : null;
        }
    }

    private FoundProgram? Look(CatalogEntry entry)
    {
        var usual = entry.Exe.SelectMany(t => Find(t)).FirstOrDefault(m => !m.IsDirectory).Path;
        var commands = Commands(entry, usual);
        var exe = usual ?? commands.FirstOrDefault()?.Exe;
        var data = new List<FoundData>();
        string? unclear = null;
        bool usualFolder = false, otherFolder = false;

        void Add(string path, bool isDirectory, FoundBy by, bool isList = false)
        {
            if (data.Any(d => DataLocator.Contains(d.Path, path)))
                return;
            data.Add(new(path, by));
            // Отдельные файлы рядом с папкой и профили, которые программа перечислила сама, вопроса не вызывают.
            usualFolder |= isDirectory && by == FoundBy.UsualPlace;
            otherFolder |= isDirectory && by is FoundBy.NearProgram or FoundBy.Settings && !isList;
        }

        foreach (var template in entry.Data)
        {
            if (template.StartsWith(ExeFolder, StringComparison.OrdinalIgnoreCase))
            {
                // Одна программа может стоять в двух местах, и у каждой копии свои данные.
                foreach (var folder in commands.Select(c => c.Exe).Append(exe).OfType<string>()
                             .Select(e => Path.GetDirectoryName(e)!).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    foreach (var (path, isDirectory) in FindData(Path.GetFullPath(folder + template[ExeFolder.Length..]), entry))
                        Add(path, isDirectory, IsUsual(path, entry) ? FoundBy.UsualPlace : FoundBy.NearProgram);
                }
            }
            else
            {
                if (profile.Expand(template) is { } expanded && !expanded.Contains('*'))
                {
                    if (guarded?.Contains(expanded, StringComparer.OrdinalIgnoreCase) == true)
                        Add(expanded, true, FoundBy.Guarded);
                    // Путь есть, а без ссылок до него не дойти: человек сам перенёс папку через mklink.
                    else if (Attributes(expanded) is not null && !Find(expanded).Any())
                        unclear ??= expanded;
                }

                foreach (var (path, isDirectory) in FindData(template, entry))
                    Add(path, isDirectory, FoundBy.UsualPlace);
            }
        }

        foreach (var hint in entry.Hints)
        {
            foreach (var place in Places(hint, commands))
            {
                var full = place + (hint.Suffix is null ? "" : "\\" + hint.Suffix);
                if (guarded?.Contains(full, StringComparer.OrdinalIgnoreCase) == true)
                    Add(full, true, FoundBy.Guarded);
                else if (IsLocal(full) && !place.Contains('*') && !place.Contains("${") && FindData(full, entry).ToList() is { Count: > 0 } paths)
                    paths.ForEach(p => Add(p.Path, p.IsDirectory, FoundBy.Settings, hint.Kind is HintKind.ProfilesIni or HintKind.Ini));
                // Параметр говорит точно, а в реестре и profiles.ini часто остаются следы удалённого.
                // Ini тоже точен, но папка без данных там обычное дело: спрашиваем, только если её нет совсем.
                else if (hint.Kind == HintKind.Argument || hint.Kind == HintKind.Ini && !(IsLocal(place + "\\") && Attributes(place) is not null))
                    unclear ??= full;
            }
        }

        return exe is null && data.Count == 0 && unclear is null ? null : new(entry, exe, data, unclear, usualFolder && otherFolder);
    }

    // Сетевые пути не трогаем: чужой ярлык заставил бы службу представиться чужому серверу.
    private static bool IsLocal(string path) =>
        path.Length > 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\' && !path.Contains("..");

    private const string ExeFolder = "%EXEDIR%";

    private bool IsUsual(string path, CatalogEntry entry) =>
        entry.Data.Any(t => !t.Contains('*') && profile.Expand(t) is { } usual && usual.Equals(path, StringComparison.OrdinalIgnoreCase));

    private IEnumerable<string> Places(DataHint hint, IReadOnlyList<LaunchCommand> commands) => hint.Kind switch
    {
        HintKind.Argument => commands.Select(c => DataLocator.Argument(c.Arguments, hint.Where)).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase),
        HintKind.Registry => _sources.RegistryValue(hint.Where, hint.Value ?? "") is { Length: > 0 } value
            && profile.Expand(value.Trim().Trim('"').Replace('/', '\\').TrimEnd('\\')) is { } place ? [place] : [],
        HintKind.ProfilesIni => profile.Expand(hint.Where) is { } ini && _sources.ReadSettings(ini) is { } text
            ? DataLocator.Profiles(text, ini) : [],
        HintKind.Ini => profile.Expand(hint.Where) is { } file && hint.Value?.Split('/') is [var section, var name]
            && _sources.ReadSettings(file) is { } settings && DataLocator.IniPath(settings, section, name) is { } folder ? [folder] : [],
        _ => [],
    };

    /// <summary>
    /// Чем запускают эту программу. Имя exe подделать легко, поэтому не на обычном месте нужна ещё подпись
    /// издателя из каталога. Издатель неизвестен: верим, только если имя exe не занято известной программой.
    /// </summary>
    private List<LaunchCommand> Commands(CatalogEntry entry, string? usual)
    {
        var names = entry.Exe.Select(e => e[(e.LastIndexOf('\\') + 1)..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _sources.Commands
            .Concat(_sources.Installed.SelectMany(p => Candidates(p, names)).Select(e => new LaunchCommand(e, [])))
            .Where(c => IsLocal(c.Exe))
            .Where(c => names.Any(n => FileSystemName.MatchesSimpleExpression(n, Path.GetFileName(c.Exe))))
            .Where(c => c.Exe.Equals(usual, StringComparison.OrdinalIgnoreCase)
                || Attributes(c.Exe) is { } a && !a.HasFlag(FileAttributes.Directory) && IsGenuine(entry, c.Exe))
            .ToList();
    }

    private readonly Dictionary<string, string?> _publishers = new(StringComparer.OrdinalIgnoreCase);

    private bool IsGenuine(CatalogEntry entry, string exe)
    {
        if (entry.Exe.SelectMany(t => Find(t)).Any(m => m.Path.Equals(exe, StringComparison.OrdinalIgnoreCase)))
            return true;
        if (!_publishers.TryGetValue(exe, out var publisher))
            _publishers[exe] = publisher = _sources.Publisher(exe);
        return entry.Publisher is null ? publisher is null : string.Equals(publisher, entry.Publisher, StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> Candidates(InstalledProgram program, HashSet<string> names)
    {
        if (program.Icon is { } icon)
            yield return icon;
        if (program.Folder is not { Length: > 0 } folder)
            yield break;
        foreach (var name in names.Where(n => !n.Contains('*')))
            yield return folder.TrimEnd('\\') + '\\' + name;
    }

    private static bool Same(FoundProgram found, InstalledProgram program) =>
        found.ExePath is { } exe && (program.Folder is { Length: > 3 } folder && DataLocator.Contains(folder, exe)
            || exe.Equals(program.Icon, StringComparison.OrdinalIgnoreCase))
        || program.Name.StartsWith(found.Program.Name, StringComparison.OrdinalIgnoreCase);

    private IEnumerable<(string Path, bool IsDirectory)> FindData(string template, CatalogEntry entry) => Find(template)
        .Where(m => !m.IsDirectory || entry.Marks.Count == 0 || HasMarks(m.Path, entry)
            || entry.ManyProfiles && IsUsual(m.Path, entry) && Find(m.Path + "\\*").Any(p => p.IsDirectory && HasMarks(p.Path, entry)))
        .DistinctBy(m => m.Path, StringComparer.OrdinalIgnoreCase);

    private bool HasMarks(string folder, CatalogEntry entry) => entry.Marks.All(mark => Find(folder + '\\' + mark).Any());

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
