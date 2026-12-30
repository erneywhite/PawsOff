using System.Runtime.InteropServices;
using PawsOff.Core;
using PawsOff.Core.Catalog;
using PawsOff.Protection;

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
            Assert.True(path.StartsWith("%EXEDIR%\\") || profile.Expand(path) is not null, path);
            // Подниматься выше можно только от папки программы: у OBS данные portable лежат на две папки выше exe.
            Assert.True(path.StartsWith("%EXEDIR%\\") || !path.Contains(".."), path);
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
    public void Disk_search_marks_are_plain_names_and_belong_to_one_program()
    {
        var searchable = Catalog.Where(e => e.Searchable).ToList();
        Assert.All(searchable, e => Assert.NotEmpty(e.Marks));
        Assert.All(searchable.SelectMany(e => e.Marks), mark => Assert.False(mark.Contains('*') || mark.Contains('\\'), mark));
        Assert.Equal(searchable.Count, searchable.Select(e => string.Join('|', e.Marks)).Distinct().Count());
    }

    [Theory]
    [InlineData("ssh", ProtectionLevel.Must)]
    [InlineData("obs", ProtectionLevel.Must)]
    public void Levels_agreed_with_the_author(string id, ProtectionLevel level) =>
        Assert.Equal(level, Catalog.Single(e => e.Id == id).Level);

    /// <summary>Из папки Signal запускается установщик обновления, а почтовый профиль со входом закрыт весь.</summary>
    [Theory]
    [InlineData("signal", @"\config.json", true)]
    [InlineData("signal", @"\sql\db.sqlite-wal", true)]
    [InlineData("signal", @"\update-cache\signal-desktop-win-x64-8.39.3.exe", false)]
    [InlineData("thunderbird", @"\a.default\logins.db", true)]
    [InlineData("exodus", @"\exodus.wallet\passphrase.json", true)]
    [InlineData("claude-desktop", @"\config.json", true)]
    [InlineData("claude-desktop", @"\CONFIG.JSON.journal", true)]
    [InlineData("claude-desktop", @"\Local State", true)]
    [InlineData("claude-desktop", @"\Network\Cookies-journal", true)]
    // Папку переименовали, чтобы добраться до файла.
    [InlineData("claude-desktop", @"\Net\Cookies", true)]
    [InlineData("claude-desktop", @"\scratch-workspaces\a\config.json", false)]
    [InlineData("claude-desktop", @"\vm_bundles\claudevm.bundle\rootfs.vhdx", false)]
    public void Closed_files_of_messengers_and_wallets(string id, string file, bool closed)
    {
        var entry = Catalog.Single(e => e.Id == id);
        Assert.Equal(closed, new VaultConfig { Id = id, Name = "", Exe = "", RealPath = "", ViewPath = "", UserSid = "", Secrets = entry.Secrets }.IsSecret(file));
    }

    /// <summary>На Windows 10 Claude под охраной не открывается.</summary>
    [Fact]
    public void Packaged_program_is_not_taken_on_an_old_windows()
    {
        Assert.All(ProgramCatalog.Load(19045), e => Assert.True(e.MinBuild == 0 || e.Support == SupportState.Planned, e.Id));
        Assert.Equal(22000, ProgramCatalog.Load(22000).Single(e => e.Id == "claude-desktop").MinBuild);
        Assert.All(ProgramCatalog.Load(22000).Where(e => e.Support == SupportState.Ready && e.Exe.Any(x => x.Contains("WindowsApps"))), e => Assert.True(e.MinBuild >= 22000, e.Id));
    }

    /// <summary>Обещать «скоро» можно только тем, кого правда научимся сторожить.</summary>
    [Fact]
    public void Barrier_is_only_where_there_is_no_guard()
    {
        Assert.Equal(["battlenet", "winscp", "putty", "teamviewer"], ProgramCatalog.Load(22000).Where(e => e.Barrier == NoGuard.Registry).Select(e => e.Id));
        Assert.All(ProgramCatalog.Load(22000), e => Assert.True(e.Barrier is null || e.Support == SupportState.Planned, e.Id));
        Assert.Equal(((NoGuard?)NoGuard.OldWindows, (NoGuard?)null), (ProgramCatalog.Load(19045).Single(e => e.Id == "claude-desktop").Barrier, ProgramCatalog.Load(22000).Single(e => e.Id == "claude-desktop").Barrier));
    }

    [Fact]
    public void Closed_files_are_named_without_folders() =>
        Assert.All(Catalog.SelectMany(e => e.Secrets), mask => Assert.True(mask.LastIndexOf('\\') <= 0 && mask.Length > 1, mask));

    [Fact]
    public void Only_checked_programs_are_ready() =>
        Assert.Equal(["telegram", "discord", "discord-phoenix", "discord-ptb", "discord-canary", "chrome", "edge", "firefox", "brave", "opera", "vivaldi", "steam", "signal", "thunderbird", "filezilla", "claude-desktop", "cursor", "vscode", "vscode-login", "exodus", "obs"], ProgramCatalog.Load(22000).Where(e => e.Support == SupportState.Ready).Select(e => e.Id));
}

public class ProgramScannerTests
{
    private const string Local = FakeProfile.Local;
    private const string Roaming = FakeProfile.Roaming;

    private static CatalogEntry Entry(string id, string[]? exe = null, string[]? data = null, ProtectionLevel level = ProtectionLevel.Must) => new()
    {
        Id = id,
        Name = id,
        Kind = ProgramKind.Other,
        Exe = exe ?? [],
        Data = data ?? [],
        Level = level,
        Support = SupportState.Planned,
        Unverified = true,
        Source = "https://example.com",
    };

    private static IReadOnlyList<FoundProgram> Scan(FakeFileSystem files, params CatalogEntry[] catalog) =>
        new ProgramScanner(files, FakeProfile.Environment).Scan(catalog).Found;

    [Fact]
    public void Finds_exe_and_data_in_the_given_profile()
    {
        var files = new FakeFileSystem()
            .File(Roaming + @"\Telegram Desktop\Telegram.exe")
            .File(Roaming + @"\Telegram Desktop\tdata\key_datas");

        var found = Assert.Single(new ProgramScanner(files, FakeProfile.Environment).Scan(ProgramCatalog.Load()).Found);

        Assert.Equal("telegram", found.Program.Id);
        Assert.Equal(Roaming + @"\Telegram Desktop\Telegram.exe", found.ExePath);
        Assert.Equal([new FoundData(Roaming + @"\Telegram Desktop\tdata", FoundBy.UsualPlace)], found.Data);
        Assert.False(found.NeedsAnswer);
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

        Assert.Equal([Local + @"\B\Profile 1\Cookies", Local + @"\B\Profile 2\Cookies"], found.Data.Select(d => d.Path));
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

        // По ссылке не идём, но о ней говорим: иначе перенесённая через mklink папка потерялась бы молча.
        var found = Assert.Single(Scan(files,
            Entry("a", ["%LOCALAPPDATA%\\link\\inside\\a.exe"]),
            Entry("b", ["%LOCALAPPDATA%\\app-*\\a.exe"], ["%APPDATA%\\data"])));
        Assert.Equal("b", found.Program.Id);
        Assert.Empty(found.Data);
        Assert.Equal(Roaming + @"\data", found.Unclear);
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
    public void Most_needed_come_first_then_by_name()
    {
        var files = new FakeFileSystem().Directory(Roaming + @"\d");
        string[] data = ["%APPDATA%\\d"];

        var found = Scan(files,
            Entry("alpha", data: data, level: ProtectionLevel.Optional),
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
                .Scan([Entry("a", ["%LOCALAPPDATA%\\app-*\\a.exe"], ["%LOCALAPPDATA%\\missing\\x"])]).Found);

            Assert.Equal(Path.Combine(root, "app-1.2", "a.exe"), found.ExePath);
            Assert.Empty(found.Data.Select(d => d.Path));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}

public class DataPlacesTests
{
    private const string Signed = "Telegram FZ-LLC";

    private static readonly CatalogEntry Telegram = new()
    {
        Id = "telegram", Name = "Telegram", Kind = ProgramKind.Telegram, Publisher = Signed,
        Exe = [@"%APPDATA%\Telegram Desktop\Telegram.exe"],
        Data = [@"%APPDATA%\Telegram Desktop\tdata", @"%EXEDIR%\tdata"],
        Hints = [new(HintKind.Argument, "-workdir", Suffix: "tdata")],
        Marks = ["key_datas"], Searchable = true,
        Level = ProtectionLevel.Must, Support = SupportState.Ready, Unverified = false, Source = "https://example.com",
    };

    private static readonly CatalogEntry Firefox = Telegram with
    {
        Id = "firefox", Name = "Firefox", Publisher = "Mozilla Corporation",
        Exe = [@"%PROGRAMFILES%\Mozilla Firefox\firefox.exe"], Data = [@"%APPDATA%\Mozilla\Firefox\Profiles\*"],
        Hints = [new(HintKind.ProfilesIni, @"%APPDATA%\Mozilla\Firefox\profiles.ini")], Marks = ["prefs.js"],
    };

    private const string Usual = FakeProfile.Roaming + @"\Telegram Desktop\tdata";

    private static FakeFileSystem Installed() => new FakeFileSystem().File(FakeProfile.Roaming + @"\Telegram Desktop\Telegram.exe");

    private static ScanResult Scan(FakeFileSystem files, FakeSources sources, params CatalogEntry[] catalog) =>
        new ProgramScanner(files, FakeProfile.Environment, sources, sources.Guarded).Scan(catalog.Length == 0 ? [Telegram] : catalog, ["Visual C++"]);

    [Fact]
    public void Portable_copy_is_found_by_its_shortcut_and_signature()
    {
        var files = new FakeFileSystem().File(@"D:\Tg\Telegram.exe").File(@"D:\Tg\tdata\key_datas")
            .File(@"D:\Fake\Telegram.exe").File(@"D:\Fake\tdata\key_datas");
        var sources = new FakeSources { Commands = [new(@"D:\Fake\Telegram.exe", []), new(@"D:\Tg\Telegram.exe", [])] };
        sources.Signatures[@"D:\Tg\Telegram.exe"] = Signed;

        var found = Assert.Single(Scan(files, sources).Found);

        Assert.Equal(@"D:\Tg\Telegram.exe", found.ExePath);
        Assert.Equal([new FoundData(@"D:\Tg\tdata", FoundBy.NearProgram)], found.Data);
        Assert.False(found.NeedsAnswer);
    }

    [Fact]
    public void Launch_argument_moves_the_data_and_two_places_need_an_answer()
    {
        var files = Installed().File(@"E:\Мои данные\tdata\key_datas");
        var sources = new FakeSources { Commands = [new(FakeProfile.Roaming + @"\Telegram Desktop\Telegram.exe", ["-workdir", @"E:\Мои данные\"])] };

        var found = Assert.Single(Scan(files, sources).Found);
        Assert.Equal([new FoundData(@"E:\Мои данные\tdata", FoundBy.Settings)], found.Data);
        Assert.False(found.NeedsAnswer);

        files.File(Usual + @"\key_datas");
        Assert.True(Assert.Single(Scan(files, sources).Found).NeedsAnswer);
    }

    [Theory]
    [InlineData(@"E:\нет такой")]
    [InlineData(@"\\server\share")]
    [InlineData(@"C:\Windows\..\Users")]
    public void Bad_place_in_settings_is_reported_not_guessed(string place)
    {
        var sources = new FakeSources { Commands = [new(FakeProfile.Roaming + @"\Telegram Desktop\Telegram.exe", ["-workdir", place])] };

        var found = Assert.Single(Scan(Installed(), sources).Found);

        Assert.Empty(found.Data);
        Assert.Equal(place + @"\tdata", found.Unclear);
        Assert.True(found.NeedsAnswer);
    }

    [Theory]
    [InlineData(@"C:\\Users\\demo\\AppData\\Roaming", null, null)]
    [InlineData(@"E:\\Стрим", @"E:\Стрим\obs-studio", null)]
    [InlineData(@"E:\\пусто", null, null)]
    [InlineData(@"Z:\\был диск", null, @"Z:\был диск\obs-studio")]
    public void Obs_profiles_place_is_read_from_its_ini(string value, string? moved, string? unclear)
    {
        var files = new FakeFileSystem().File(@"C:\Program Files\obs-studio\bin\64bit\obs64.exe").Directory(@"E:\пусто")
            .File(FakeProfile.Roaming + @"\obs-studio\global.ini");
        if (moved is not null)
            files.File(moved + @"\basic\profiles\Мой\service.json");
        var sources = new FakeSources();
        sources.Settings[FakeProfile.Roaming + @"\obs-studio\global.ini"] = $"[General]\r\nProfiles=x\r\n[Locations]\r\nProfiles={value}\r\n";

        var found = Assert.Single(Scan(files, sources, ProgramCatalog.Load().Single(e => e.Id == "obs")).Found);

        // Обычная папка остаётся под охраной всегда: ключи плагинов и вход браузера лежат в ней.
        var usual = new FoundData(FakeProfile.Roaming + @"\obs-studio", FoundBy.UsualPlace);
        Assert.Equal(moved is null ? [usual] : [usual, new FoundData(moved, FoundBy.Settings)], found.Data);
        Assert.Equal(unclear, found.Unclear);
        Assert.Equal(unclear is not null, found.NeedsAnswer);
    }

    // Проверка на настоящем каталоге: место Steam из реестра, portable OBS, переменная окружения.
    [Fact]
    public void Real_catalog_finds_moved_data_without_false_questions()
    {
        const string obs = @"D:\obs\bin\64bit\obs64.exe";
        var files = new FakeFileSystem()
            .File(@"D:\Steam\config\loginusers.vdf").File(@"D:\Steam\ssfn123").File(FakeProfile.Local + @"\Steam\local.vdf")
            .File(obs).File(@"D:\obs\config\obs-studio\basic\profiles\Мой\service.json")
            .File(FakeProfile.User + @"\ai\auth.json");
        var sources = new FakeSources { Commands = [new(obs, ["-p"])] };
        sources.Signatures[obs] = "OBS Project, LLC";
        sources.Registry[@"HKCU\Software\Valve\Steam|SteamPath"] = "D:/Steam";
        sources.Registry[@"HKCU\Environment|CODEX_HOME"] = @"%USERPROFILE%\ai";

        var found = Scan(files, sources, [.. ProgramCatalog.Load()]).Found.ToDictionary(f => f.Program.Id);

        Assert.Equal(["codex", "obs", "steam"], found.Keys.Order());
        Assert.Equal([new FoundData(FakeProfile.Local + @"\Steam", FoundBy.UsualPlace)], found["steam"].Data);
        Assert.Equal([new FoundData(@"D:\obs\config\obs-studio", FoundBy.NearProgram)], found["obs"].Data);
        Assert.Equal([new FoundData(FakeProfile.User + @"\ai\auth.json", FoundBy.Settings)], found["codex"].Data);
        Assert.All(found.Values, f => Assert.False(f.NeedsAnswer, f.Program.Id));
    }

    [Fact]
    public void Folder_without_marks_is_not_data()
    {
        var found = Assert.Single(Scan(Installed().Directory(Usual), new FakeSources()).Found);

        Assert.False(found.HasData);
        Assert.False(found.NeedsAnswer);
    }

    [Fact]
    public void Guarded_folder_is_known_although_it_is_a_link()
    {
        var files = Installed().Directory(Usual).Link(Usual);

        var found = Assert.Single(Scan(files, new FakeSources { Guarded = [Usual] }).Found);

        Assert.Equal([new FoundData(Usual, FoundBy.Guarded)], found.Data);
    }

    [Fact]
    public void Firefox_profile_outside_the_usual_folder_is_read_from_the_ini()
    {
        const string home = FakeProfile.Roaming + @"\Mozilla\Firefox";
        var files = new FakeFileSystem().File(home + @"\Profiles\a.default\prefs.js").File(@"D:\ff\prefs.js");
        var sources = new FakeSources();
        sources.Settings[home + @"\profiles.ini"] =
            "[Install308]\r\nDefault=Profiles/a.default\r\n\r\n[Profile1]\r\nName=x\r\nIsRelative=0\r\nPath=D:\\ff\r\n[Profile0]\r\nIsRelative=1\r\nPath=Profiles/a.default\r\n[Profile2]\nPath=D:\\gone\nIsRelative=0\n[General]\r\nVersion=2";

        var found = Assert.Single(Scan(files, sources, Firefox).Found);

        Assert.Equal([new FoundData(home + @"\Profiles\a.default", FoundBy.UsualPlace), new(@"D:\ff", FoundBy.Settings)], found.Data);
        Assert.Null(found.Unclear);
    }

    [Fact]
    public void Registry_tells_where_steam_is()
    {
        var steam = Telegram with
        {
            Id = "steam", Name = "Steam", Exe = [@"%PROGRAMFILES(X86)%\Steam\steam.exe"], Data = [@"%PROGRAMFILES(X86)%\Steam\config"],
            Hints = [new(HintKind.Registry, @"HKCU\Software\Valve\Steam", "SteamPath", "config")], Marks = ["loginusers.vdf"],
        };
        var sources = new FakeSources();
        sources.Registry[@"HKCU\Software\Valve\Steam|SteamPath"] = "d:/games/steam";

        var found = Assert.Single(Scan(new FakeFileSystem().File(@"d:\games\steam\config\loginusers.vdf"), sources, steam).Found);

        Assert.Equal([new FoundData(@"d:\games\steam\config", FoundBy.Settings)], found.Data);
    }

    [Fact]
    public void Other_programs_are_unknown_unless_surely_harmless()
    {
        var sources = new FakeSources
        {
            Installed = [new("Microsoft Visual C++ 2022", "Microsoft", null, null), new("Какой-то кошелёк", null, @"D:\w", null),
                new("Telegram Desktop", Signed, FakeProfile.Roaming + @"\Telegram Desktop", null)],
        };

        Assert.Equal([new("Какой-то кошелёк", null, false, @"D:\w"), new OtherProgram("Microsoft Visual C++ 2022", "Microsoft", true)],
            Scan(Installed(), sources).Others);
    }

    [Fact]
    public void Disk_search_finds_forgotten_copies_and_skips_links_and_closed_folders()
    {
        var files = new FakeFileSystem()
            .File(@"D:\backup\2024\tdata\key_datas")
            .File(@"D:\closed\tdata\key_datas").Denied(@"D:\closed")
            .File(@"D:\link\tdata\key_datas").Link(@"D:\link")
            .File(Usual + @"\key_datas");

        var copies = new DiskSearch(files, [Telegram]).Run([@"C:\", @"D:\"], [Usual]).Copies;

        Assert.Equal((Telegram, @"D:\backup\2024\tdata"), Assert.Single(copies));
    }

    [Theory]
    [InlineData("--user-data-dir=D:\\x", "D:\\x")]
    [InlineData("--User-Data-Dir=\"D:/x y/\"", "D:\\x y")]
    [InlineData("--user-data-dirs=D:\\x", null)]
    public void Argument_forms(string argument, string? expected) =>
        Assert.Equal(expected, DataLocator.Argument(["--other", argument], "--user-data-dir"));

    [Fact]
    public void Real_shortcut_is_parsed_and_broken_ones_are_ignored()
    {
        using var folder = new TempFolder();
        var path = folder.File("я.lnk");
        // Не через WScript.Shell: он теряет кириллицу. Так ярлыки пишет сам Проводник.
        var link = (IShellLinkW)Activator.CreateInstance(Type.GetTypeFromCLSID(new("00021401-0000-0000-C000-000000000046"))!)!;
        link.SetPath(Path.Combine(Environment.SystemDirectory, "notepad.exe"));
        link.SetArguments("-workdir \"D:\\Мои данные\"");
        link.SetDescription("Описание");
        ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Save(path, false);
        var bytes = File.ReadAllBytes(path);

        var parsed = ShortcutFile.Parse(bytes);
        Assert.Equal(Path.Combine(Environment.SystemDirectory, "notepad.exe"), parsed?.Target, ignoreCase: true);
        Assert.Equal("-workdir \"D:\\Мои данные\"", parsed?.Arguments);
        // Ни обрезанный, ни испорченный ярлык не должен уронить службу.
        var random = new Random(1);
        for (var length = 0; length < bytes.Length; length++)
            ShortcutFile.Parse(bytes.AsSpan(0, length));
        for (var i = 0; i < 20_000; i++)
        {
            var broken = bytes.ToArray();
            for (var n = 0; n < 4; n++)
                broken[random.Next(broken.Length)] = (byte)random.Next(256);
            ShortcutFile.Parse(broken);
        }
    }
}

[ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IShellLinkW
{
    void GetPath(IntPtr file, int size, IntPtr find, uint flags);
    void GetIDList(out IntPtr list);
    void SetIDList(IntPtr list);
    void GetDescription(IntPtr name, int size);
    void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
    void GetWorkingDirectory(IntPtr directory, int size);
    void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
    void GetArguments(IntPtr arguments, int size);
    void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
    void GetHotkey(out short key);
    void SetHotkey(short key);
    void GetShowCmd(out int show);
    void SetShowCmd(int show);
    void GetIconLocation(IntPtr path, int size, out int icon);
    void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int icon);
    void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
    void Resolve(IntPtr window, uint flags);
    void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
}

public class KeyFileTests
{
    // Заголовки настоящих форматов, сами ключи ненастоящие.
    [Theory]
    [InlineData("-----BEGIN OPENSSH PRIVATE KEY-----\nb3BlbnNzaC1rZXktdjEAAAAABG5vbmUAAAAEbm9uZQ", KeyKind.Ssh, false)]
    [InlineData("-----BEGIN OPENSSH PRIVATE KEY-----\r\nb3BlbnNzaC1rZXktdjEAAAAACmFlczI1Ni1jdHI", KeyKind.Ssh, true)]
    [InlineData("PuTTY-User-Key-File-3: ssh-ed25519\r\nEncryption: none\r\n", KeyKind.Ssh, false)]
    [InlineData("PuTTY-User-Key-File-2: ssh-rsa\r\nEncryption: aes256-cbc\r\n", KeyKind.Ssh, true)]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----\nProc-Type: 4,ENCRYPTED\n", KeyKind.Pem, true)]
    [InlineData("\uFEFF\n-----BEGIN RSA PRIVATE KEY-----\nMIIE", KeyKind.Pem, false)]
    [InlineData("-----BEGIN PRIVATE KEY-----\nMIIE", KeyKind.Pem, false)]
    [InlineData("-----BEGIN ENCRYPTED PRIVATE KEY-----\nMIIE", KeyKind.Pem, true)]
    public void Private_keys_are_recognized(string head, KeyKind kind, bool password) =>
        Assert.Equal((kind, password), KeyFile.Recognize(System.Text.Encoding.UTF8.GetBytes(head)));

    [Theory]
    [InlineData("-----BEGIN CERTIFICATE-----\nMIIE")]
    [InlineData("-----BEGIN PUBLIC KEY-----\nMIIE")]
    [InlineData("ssh-ed25519 AAAAC3 user@pc")]
    [InlineData("Как сделать ключ: -----BEGIN RSA PRIVATE KEY-----")]
    [InlineData("")]
    public void Public_parts_and_texts_are_not_keys(string head) =>
        Assert.Null(KeyFile.Recognize(System.Text.Encoding.UTF8.GetBytes(head)));

    [Theory]
    [InlineData("server1", 0, 400, true)]
    [InlineData("мой ключ.docx.bin", 0, 400, true)]
    [InlineData("id_rsa.pub", 0, 400, false)]
    [InlineData("photo.jpg", 0, 400, false)]
    [InlineData("ssh_host_rsa_key", 0, 400, false)]
    [InlineData("server1", 0, 5_000_000, false)]
    [InlineData("server1", 0x400000, 400, false)] // лежит только в облаке
    [InlineData("server1", 0x400, 400, false)] // ссылка
    public void Only_likely_files_are_opened(string name, int attributes, long size, bool expected) =>
        Assert.Equal(expected, KeyFile.IsCandidate(name, (FileAttributes)attributes, size));

    [Fact]
    public void Config_points_to_keys_elsewhere() =>
        Assert.Equal([@"C:\Users\demo\keys\a", @"D:\мои ключи\prod", @"E:\b.pem"], KeyFile.FromSshConfig(
            "Host a\n  IdentityFile ~/keys/a\r\n  identityfile \"D:\\мои ключи\\prod\"\n IdentityFile=E:/b.pem\n#IdentityFile F:/no\n IdentityFile \\\\srv\\k\n IdentityFile ~/keys/a",
            FakeProfile.User));

    [Fact]
    public void Real_disk_search_finds_scattered_keys()
    {
        using var folder = new TempFolder();
        void Put(string name, string head)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(folder.File(name))!);
            File.WriteAllText(folder.File(name), head + new string('A', 300));
        }

        const string key = "-----BEGIN OPENSSH PRIVATE KEY-----\nb3BlbnNzaC1rZXktdjEAAAAABG5vbmU";
        Put(@"старое\prod", key);
        Put(@"node_modules\x\test_key.pem", key);
        Put(@"старое\cert.pem", "-----BEGIN CERTIFICATE-----\n");

        var found = new DiskSearch(new PhysicalFileSystem(), [], new PhysicalFileHead()).Run([Path.GetDirectoryName(folder.File("x"))!], []);

        Assert.Equal(new FoundKey(folder.File(@"старое\prod"), KeyKind.Ssh, false), Assert.Single(found.Keys));
    }
}

internal sealed class FakeSources : IScanSources
{
    public IReadOnlyList<InstalledProgram> Installed { get; init; } = [];
    public IReadOnlyList<LaunchCommand> Commands { get; init; } = [];
    public IReadOnlyList<string> Browsers { get; init; } = [];
    public Dictionary<string, string> Names { get; } = [];
    public string? ProductName(string exe) => Names.GetValueOrDefault(exe);
    public string[] Guarded { get; init; } = [];
    public Dictionary<string, string> Registry { get; } = [];
    public Dictionary<string, string> Settings { get; } = [];
    public Dictionary<string, string> Signatures { get; } = [];

    public string? RegistryValue(string key, string name) => Registry.GetValueOrDefault(key + "|" + name);
    public string? ReadSettings(string path) => Settings.GetValueOrDefault(path);
    public string? Publisher(string exe) => Signatures.GetValueOrDefault(exe);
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

    public IEnumerable<(string Name, FileAttributes Attributes, long Size)> GetEntries(string directory) =>
        GetNames(directory).Select(n => (n, _entries[directory.TrimEnd('\\') + '\\' + n], 1000L));

    private void Check(string path)
    {
        if (_denied.Contains(path))
            throw new UnauthorizedAccessException(path);
    }
}
