using PawsOff.App;
using PawsOff.App.ViewModels;
using PawsOff.Core;
using PawsOff.Core.Catalog;
using PawsOff.Protection;

namespace PawsOff.Tests;

/// <summary>Браузеры, которых нет в каталоге, узнаём по движку.</summary>
[Collection("Loc")]
public sealed class BrowserForkTests
{
    private const string Local = FakeProfile.Local, Roaming = FakeProfile.Roaming, Programs = @"C:\Program Files";
    private const string Thorium = Local + @"\Thorium\Application\thorium.exe", ThoriumData = Local + @"\Thorium\User Data";
    private const string Fox = Programs + @"\Waterfox\waterfox.exe", FoxData = Roaming + @"\Waterfox\Profiles";
    private const string Ini = "[App]\r\nVendor=WaterfoxLimited\r\nName=Waterfox\r\nProfile=Waterfox\r\n";
    private static readonly IReadOnlyList<CatalogEntry> Catalog = ProgramCatalog.LoadAll();

    private static FakeFileSystem Disk() => new FakeFileSystem()
        .File(Thorium).File(Local + @"\Thorium\Application\138.0.1.2\chrome.dll").File(ThoriumData + @"\Local State")
        .File(Fox).File(Programs + @"\Waterfox\xul.dll").File(FoxData + @"\a.default\cookies.sqlite");

    private static FakeSources Sources(params string[] browsers) => new() { Browsers = browsers, Settings = { [Programs + @"\Waterfox\application.ini"] = Ini } };

    private static IReadOnlyList<FoundProgram> Scan(FakeFileSystem disk, IScanSources sources, string[]? guarded = null) =>
        new ProgramScanner(disk, FakeProfile.Environment, sources, guarded ?? (sources as FakeSources)?.Guarded).Scan(ProgramCatalog.Load()).Found;

    [Fact]
    public void Families_give_rules_to_known_browsers()
    {
        Assert.Contains("remote-debugging-port", Catalog.Single(e => e.Id == "vivaldi").Forbid);
        Assert.Contains("Login Data", Catalog.Single(e => e.Id == "chrome").Databases);
        Assert.Contains("XUL_APP_FILE", Catalog.Single(e => e.Id == "firefox").ForbidEnv);
        Assert.All(ProgramCatalog.Load(), e => Assert.True(e.Family is null || ProgramCatalog.LoadFamilies().Any(f => f.Id == e.Family), e.Id));
    }

    [Fact]
    public void Both_engines_are_found_with_their_profiles()
    {
        var sources = Sources(Fox, Thorium, Local + @"\Thorium\Application\chrome_proxy.exe");
        sources.Signatures[Fox] = "Waterfox Ltd";
        sources.Names[Fox] = "Waterfox";
        var found = Scan(Disk(), sources);

        var fox = Assert.Single(found, f => f.Program.Name == "Waterfox");
        Assert.Equal((FoxData, "Waterfox Ltd", SupportState.Ready), (Assert.Single(fox.Data).Path, fox.Program.Publisher, fox.Program.Support));
        // Без подписи и в профиле: показываем, но сторожить не беремся.
        var thorium = Assert.Single(found, f => f.Program.Name == "thorium");
        Assert.Equal((ThoriumData, SupportState.Planned), (Assert.Single(thorium.Data).Path, thorium.Program.Support));
        Assert.Equal(2, found.Count);
        Assert.All(found, f => Assert.True(ProgramId.IsFork(f.Program.Id)));
    }

    [Fact]
    public void Guarded_profile_is_still_found()
    {
        var disk = new FakeFileSystem().File(Fox).File(Programs + @"\Waterfox\xul.dll").Directory(FoxData).Link(FoxData);
        var sources = new FakeSources { Browsers = [Fox], Guarded = [FoxData], Settings = { [Programs + @"\Waterfox\application.ini"] = Ini } };
        Assert.Equal(FoundBy.Guarded, Assert.Single(Assert.Single(Scan(disk, sources)).Data).By);
    }

    [Fact]
    public void Profile_of_a_known_browser_is_never_given_to_a_fork()
    {
        const string fake = Local + @"\Google\Chrome\Application\evil.exe";
        var disk = new FakeFileSystem().File(fake).File(Local + @"\Google\Chrome\Application\chrome.dll").File(Local + @"\Google\Chrome\User Data\Local State");
        Assert.DoesNotContain(Scan(disk, Sources(fake)), f => f.Program.IsFork);
    }

    [Theory]
    [InlineData("Vendor=x\r\nName=..\\..\\y")]
    [InlineData("Profile=C:\\Windows")]
    [InlineData("Name=\\\\server\\share")]
    [InlineData("")]
    public void Odd_settings_do_not_lead_outside(string lines) =>
        Assert.Null(BrowserFork.Look(Fox, FakeProfile.Environment, Disk(), _ => "[App]\r\n" + lines));

    [Theory]
    [InlineData("Waterfox", "Waterfox")]
    [InlineData(null, "waterfox")]
    [InlineData("Google Chrome", "Google Chrome (Waterfox)")]
    [InlineData("a\u202Eb\nc", "abc")]
    public void Name_cannot_pass_for_a_known_program(string? product, string name) => Assert.Equal(name, BrowserFork.NameOf(Fox, product, Catalog));

    private static VaultConfig? Check(string id, string place, string exe, Fork? fork) =>
        GuardClaim.Check(new(id, place, exe, "S-1-5-21-1"), Catalog, FakeProfile.User, [@"C:\Windows"], _ => fork);

    [Fact]
    public void Guard_checks_the_place_itself()
    {
        var fork = new Fork(BrowserFork.Firefox, [FoxData]);
        var id = ProgramId.OfCopy(BrowserFork.Firefox, FoxData);
        var rules = Check(id, FoxData, Fox, fork)!;
        Assert.Contains("marionette", rules.Forbid);
        Assert.Null(rules.Publisher);

        const string other = Roaming + @"\Zen\Profiles", known = Roaming + @"\Mozilla\Firefox\Profiles";
        Assert.Null(Check(id, FoxData, Fox, null));
        Assert.Null(Check(id, FoxData, Fox, fork with { Family = BrowserFork.Chromium }));
        Assert.Null(Check(ProgramId.OfCopy(BrowserFork.Firefox, other), other, Fox, fork));
        Assert.Null(Check(BrowserFork.Firefox, FoxData, Fox, fork));
        Assert.Null(Check(BrowserFork.Firefox + "-00000000", FoxData, Fox, fork));
        Assert.Null(Check(ProgramId.OfCopy(BrowserFork.Firefox, known), known, Fox, new(BrowserFork.Firefox, [known])));
    }

    [Fact]
    public void Without_a_signature_only_program_files_will_do()
    {
        VaultConfig Rules(string exe) => new() { Id = "x", Name = "x", Exe = exe, RealPath = "", ViewPath = "", UserSid = "" };
        var signed = GuardClaim.Sign(Rules(Thorium), "Someone", false, false, "Thorium|t.exe", FakeProfile.User)!;
        Assert.Contains(Programs + @"\Thorium\Application\thorium.exe", signed.Masks);
        Assert.DoesNotContain(Thorium, signed.Masks);
        Assert.Equal(("Someone", "Thorium|t.exe"), (signed.Publisher, signed.Product));
        Assert.True(GuardClaim.Sign(Rules(Fox), null, true, true, null, FakeProfile.User)!.AllowUnsigned);
        Assert.Null(GuardClaim.Sign(Rules(Fox), null, false, true, null, FakeProfile.User));
        Assert.Null(GuardClaim.Sign(Rules(Thorium), null, true, false, null, FakeProfile.User));
    }

    [Fact]
    public void Two_forks_are_two_programs_and_not_a_move()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        try
        {
            const string zen = Programs + @"\Zen\zen.exe", zenData = Roaming + @"\zen\Profiles";
            var sources = Sources(Fox);
            sources.Signatures[Fox] = sources.Signatures[zen] = "Someone";
            var disk = Disk();
            var guard = new DemoGuard();
            foreach (var p in guard.Programs)
                guard.Remove(p.Id);
            var browsers = new[] { Fox };
            var registry = new ProgramRegistry(guard, path, _ => new([.. Scan(disk, new FakeSources
            {
                Browsers = browsers, Settings = { [Programs + @"\Waterfox\application.ini"] = Ini, [Programs + @"\Zen\application.ini"] = "[App]\nName=zen" },
                Signatures = { [Fox] = "Someone", [zen] = "Someone" },
            })], []));
            registry.Check("u", []);
            var card = Assert.Single(registry.Get("u", true).Programs, p => p.IsFork);
            Assert.False(card.Copy);
            Assert.True(registry.Guard("u", card.Id).Success);

            disk.File(zen).File(Programs + @"\Zen\xul.dll").File(zenData + @"\b\cookies.sqlite");
            browsers = [Fox, zen];
            registry.Check("u", [card.Id]);
            var cards = registry.Get("u", false).Programs.Where(p => p.IsFork).ToArray();
            Assert.Equal(2, cards.Length);
            Assert.All(cards, c => Assert.Null(c.Move));
            Assert.Equal(ProgramChoice.Undecided, cards.Single(c => c.Id != card.Id).Choice);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Two_publishers_on_one_profile_are_shown_and_not_chosen()
    {
        const string fake = Local + @"\Fake\fake.exe", other = Local + @"\Other\other.exe";
        var disk = Disk().File(fake).File(Local + @"\Fake\xul.dll").File(other).File(Local + @"\Other\xul.dll");
        FakeSources With(params string[] browsers) => new()
        {
            Browsers = browsers, Signatures = { [fake] = "Thief", [other] = "Waterfox Ltd", [Fox] = "Waterfox Ltd" },
            Settings = { [Local + @"\Fake\application.ini"] = Ini, [Local + @"\Other\application.ini"] = Ini, [Programs + @"\Waterfox\application.ini"] = Ini },
        };
        var disputed = Assert.Single(Scan(disk, With(fake, other)));
        Assert.Equal((2, SupportState.Planned), (disputed.Rivals.Count, disputed.Program.Support));
        // Настоящий стоит там, куда пишет только администратор: спора нет.
        var clear = Assert.Single(Scan(disk, With(fake, Fox)));
        Assert.Equal((Fox, 0, SupportState.Ready), (clear.ExePath, clear.Rivals.Count, clear.Program.Support));
        // Уже под охраной: подделка её не сорвёт.
        Assert.Equal((0, SupportState.Ready), (Assert.Single(Scan(disk, With(fake, other), [FoxData])) is var kept ? kept.Rivals.Count : -1, kept.Program.Support));
    }

    [Fact]
    public void Same_publisher_is_not_enough_when_the_product_is_remembered()
    {
        // Проверка подписи идёт раньше, чем вопрос, кто запустился первым.
        var exe = Environment.ProcessPath!;
        Rejection Check(string? product) => new ProgramIdentity(exe, Signatures.Publisher(exe)) { Product = product }.Check(Environment.ProcessId)!;
        Assert.Equal(DenialReason.StartedBeforeGuard, Check(WindowsSources.ProductOf(exe)!).Reason);
        Assert.Contains("другая программа", Check("LibreWolf|librewolf.exe").Detail);
    }

    [Theory]
    [InlineData(NoGuard.Registry, "Registry")]
    [InlineData(NoGuard.OldWindows, "OldWindows")]
    [InlineData(null, "Soon")]
    public void Page_promises_a_guard_only_when_there_will_be_one(NoGuard? why, string key)
    {
        var card = new ProgramCard("some", "Some", ProgramKind.Game, ProtectionLevel.Must, false, false, null, Thorium, [ThoriumData], null, ProgramChoice.Undecided, null) { Barrier = why };
        var model = new ProgramsViewModel(_ => Task.FromResult(GuardActionResult.Ok));
        model.Load(new([card], [], []), new Dictionary<string, ProtectedProgramState>());
        model.Select("some");
        Assert.Equal((Loc.T("Page_" + key), Loc.T($"Page_{key}Tail")), (model.Page!.Status, model.Page.Tail));
        Assert.Contains(model.Rows.OfType<NoteRow>(), r => r.Title == Loc.T("Programs_" + key));
    }

    [Fact]
    public void Page_says_why_it_cannot_guard()
    {
        ProgramCard Card(string id, bool ready, string? publisher) => new(id, "Thorium", ProgramKind.Browser, ProtectionLevel.Must, ready, false, publisher, Thorium, [ThoriumData], null, ProgramChoice.Undecided, null);
        var model = new ProgramsViewModel(_ => Task.FromResult(GuardActionResult.Ok));
        model.Load(new([Card("chromium-fork-1a2b3c4d", false, null)], [], []), new Dictionary<string, ProtectedProgramState>());
        model.Select("chromium-fork-1a2b3c4d");
        Assert.Equal(Loc.T("Page_NoSignature"), model.Page!.Status);
        Assert.False(model.Page.HasChoice);
        Assert.DoesNotContain(model.Page.Facts, f => f.Value == Loc.T("Problem_Loose"));

        model.Load(new([Card("chromium-fork-1a2b3c4d", true, "Someone")], [], []), new Dictionary<string, ProtectedProgramState>());
        Assert.True(model.Page!.HasChoice);
        Assert.Contains(model.Page.Facts, f => f.Value == Loc.T("Fork_Signed"));
        var disputed = Card("chromium-fork-1a2b3c4d", false, "Someone") with { Rivals = [Thorium, Fox] };
        model.Load(new([disputed], [], []), new Dictionary<string, ProtectedProgramState>());
        Assert.Equal(Loc.T("Page_Rivals"), model.Page.Status);
        Assert.DoesNotContain(model.Page.Facts, f => f.Value == "Someone");
        model.Load(new([Card("chromium-fork-1a2b3c4d", true, "Someone")], [], []), new Dictionary<string, ProtectedProgramState>());
        Assert.Contains(model.Page.Facts, f => f.Value == "Someone");
    }
}
