using PawsOff.Core;
using PawsOff.Core.Catalog;

namespace PawsOff.Tests;

public class CatalogDataTests
{
    private static readonly IReadOnlyList<CatalogEntry> Catalog = ProgramCatalog.Load();

    [Fact]
    public void Ids_and_names_are_unique()
    {
        Assert.Equal(Catalog.Count, Catalog.Select(e => e.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(Catalog.Count, Catalog.Select(e => e.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void Every_path_starts_with_a_known_variable()
    {
        var profile = FakeProfile.Environment;
        Assert.All(Catalog.SelectMany(e => e.Exe.Concat(e.Data)), path =>
        {
            Assert.StartsWith("%", path);
            Assert.NotNull(profile.Expand(path));
            Assert.DoesNotContain("..", path);
        });
        Assert.All(Catalog, e => Assert.True(e.Exe.Count + e.Data.Count > 0, e.Id));
    }

    [Fact]
    public void Facts_have_sources()
    {
        Assert.All(Catalog, e =>
        {
            Assert.StartsWith("https://", e.Source);
            Assert.Equal(e.Publisher is null, e.PublisherSource is null);
            // Без издателя запись с программой считается непроверенной.
            if (e.Publisher is null && e.Exe.Count > 0)
                Assert.True(e.Unverified, e.Id);
        });
    }

    [Fact]
    public void Only_telegram_desktop_is_ready() =>
        Assert.Equal(["telegram"], Catalog.Where(e => e.Support == SupportState.Ready).Select(e => e.Id));
}

public class ProgramScannerTests
{
    private const string Local = FakeProfile.Local;
    private const string Roaming = FakeProfile.Roaming;

    private static CatalogEntry Entry(string id, string[]? exe = null, string[]? data = null, bool recommended = true) => new()
    {
        Id = id,
        Name = id,
        Kind = ProgramKind.Other,
        Exe = exe ?? [],
        Data = data ?? [],
        Recommended = recommended,
        Support = SupportState.Planned,
        Unverified = true,
        Source = "https://example.com",
    };

    private static IReadOnlyList<FoundProgram> Scan(FakeFileSystem files, params CatalogEntry[] catalog) =>
        new ProgramScanner(files, FakeProfile.Environment).Scan(catalog);

    [Fact]
    public void Finds_exe_and_data_in_the_given_profile()
    {
        var files = new FakeFileSystem()
            .File(Roaming + @"\Telegram Desktop\Telegram.exe")
            .Directory(Roaming + @"\Telegram Desktop\tdata");

        var found = Assert.Single(new ProgramScanner(files, FakeProfile.Environment).Scan(ProgramCatalog.Load()));

        Assert.Equal("telegram", found.Program.Id);
        Assert.Equal(Roaming + @"\Telegram Desktop\Telegram.exe", found.ExePath);
        Assert.Equal([Roaming + @"\Telegram Desktop\tdata"], found.DataPaths);
        Assert.True(found.Recommended);
    }

    [Fact]
    public void Data_without_exe_is_enough_and_nothing_means_nothing()
    {
        var files = new FakeFileSystem().Directory(FakeProfile.User + @"\.ssh");

        var found = Assert.Single(Scan(files,
            Entry("ssh", data: ["%USERPROFILE%\\.ssh"]),
            Entry("absent", ["%APPDATA%\\no.exe"], ["%APPDATA%\\no"])));

        Assert.Equal("ssh", found.Program.Id);
        Assert.Null(found.ExePath);
    }

    [Fact]
    public void A_folder_is_not_an_exe()
    {
        var files = new FakeFileSystem().Directory(Local + @"\x.exe");

        Assert.Empty(Scan(files, Entry("x", ["%LOCALAPPDATA%\\x.exe"])));
    }

    [Fact]
    public void Highest_app_version_wins()
    {
        var files = new FakeFileSystem()
            .File(Local + @"\Discord\app-1.0.9\Discord.exe")
            .File(Local + @"\Discord\app-1.0.10\Discord.exe")
            .Directory(Local + @"\Discord\app-1.0.11");

        var found = Assert.Single(Scan(files, Entry("d", ["%LOCALAPPDATA%\\Discord\\app-*\\Discord.exe"])));

        // В самой новой папке exe ещё нет: обновление не закончено.
        Assert.Equal(Local + @"\Discord\app-1.0.10\Discord.exe", found.ExePath);
    }

    [Fact]
    public void Star_returns_every_matching_data_folder()
    {
        var files = new FakeFileSystem()
            .File(Local + @"\B\Profile 1\Cookies")
            .File(Local + @"\B\Profile 2\Cookies")
            .File(Local + @"\B\Other\Cookies");

        var found = Assert.Single(Scan(files, Entry("b", data: ["%LOCALAPPDATA%\\B\\Profile *\\Cookies"])));

        Assert.Equal([Local + @"\B\Profile 1\Cookies", Local + @"\B\Profile 2\Cookies"], found.DataPaths);
    }

    [Fact]
    public void Links_are_not_followed()
    {
        var files = new FakeFileSystem()
            .File(Local + @"\link\inside\a.exe")
            .Link(Local + @"\link")
            .File(Local + @"\app-2.0\a.exe")
            .Link(Local + @"\app-2.0\a.exe")
            .Directory(Roaming + @"\data")
            .Link(Roaming + @"\data");

        Assert.Empty(Scan(files,
            Entry("a", ["%LOCALAPPDATA%\\link\\inside\\a.exe"]),
            Entry("b", ["%LOCALAPPDATA%\\app-*\\a.exe"], ["%APPDATA%\\data"])));
    }

    [Fact]
    public void Access_errors_do_not_stop_the_scan()
    {
        var files = new FakeFileSystem()
            .Directory(Local + @"\closed\app-1.0")
            .Denied(Local + @"\closed")
            .Directory(Roaming + @"\open");

        var found = Scan(files,
            Entry("closed", ["%LOCALAPPDATA%\\closed\\app-*\\a.exe"], ["%LOCALAPPDATA%\\closed"]),
            Entry("open", data: ["%APPDATA%\\open"]));

        Assert.Equal("open", Assert.Single(found).Program.Id);
    }

    [Fact]
    public void Recommended_come_first_then_by_name()
    {
        var files = new FakeFileSystem().Directory(Roaming + @"\d");
        string[] data = ["%APPDATA%\\d"];

        var found = Scan(files,
            Entry("alpha", data: data, recommended: false),
            Entry("zulu", data: data),
            Entry("Mike", data: data));

        Assert.Equal(["Mike", "zulu", "alpha"], found.Select(f => f.Program.Id));
    }

    [Fact]
    public void Real_file_system_works_on_a_temporary_folder()
    {
        var root = Directory.CreateTempSubdirectory("pawsoff-scan-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "app-1.2"));
            File.WriteAllText(Path.Combine(root, "app-1.2", "a.exe"), "");
            var profile = FakeProfile.Environment with { LocalAppData = root };

            var found = Assert.Single(new ProgramScanner(new PhysicalFileSystem(), profile)
                .Scan([Entry("a", ["%LOCALAPPDATA%\\app-*\\a.exe"], ["%LOCALAPPDATA%\\missing\\x"])]));

            Assert.Equal(Path.Combine(root, "app-1.2", "a.exe"), found.ExePath);
            Assert.Empty(found.DataPaths);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}

internal static class FakeProfile
{
    public const string User = @"C:\Users\demo";
    public const string Roaming = User + @"\AppData\Roaming";
    public const string Local = User + @"\AppData\Local";

    public static readonly ProfileEnvironment Environment = new()
    {
        UserProfile = User,
        AppData = Roaming,
        LocalAppData = Local,
        ProgramFiles = @"C:\Program Files",
        ProgramFilesX86 = @"C:\Program Files (x86)",
        ProgramData = @"C:\ProgramData",
    };
}

internal sealed class FakeFileSystem : IScanFileSystem
{
    private readonly Dictionary<string, FileAttributes> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _denied = new(StringComparer.OrdinalIgnoreCase);

    public FakeFileSystem File(string path) => Add(path, FileAttributes.Normal);
    public FakeFileSystem Directory(string path) => Add(path, FileAttributes.Directory);

    public FakeFileSystem Link(string path)
    {
        _entries[path] |= FileAttributes.ReparsePoint;
        return this;
    }

    public FakeFileSystem Denied(string path)
    {
        _denied.Add(path);
        return this;
    }

    private FakeFileSystem Add(string path, FileAttributes attributes)
    {
        for (var slash = path.LastIndexOf('\\'); slash > 2; slash = path.LastIndexOf('\\', slash - 1))
            _entries.TryAdd(path[..slash], FileAttributes.Directory);
        _entries.TryAdd(path, attributes);
        return this;
    }

    public FileAttributes? GetAttributes(string path)
    {
        Check(path);
        return _entries.TryGetValue(path, out var attributes) ? attributes : null;
    }

    public IEnumerable<string> GetNames(string directory)
    {
        Check(directory);
        var prefix = directory.TrimEnd('\\') + '\\';
        return _entries.Keys
            .Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && k.IndexOf('\\', prefix.Length) < 0)
            .Select(k => k[prefix.Length..]);
    }

    private void Check(string path)
    {
        if (_denied.Contains(path))
            throw new UnauthorizedAccessException(path);
    }
}
