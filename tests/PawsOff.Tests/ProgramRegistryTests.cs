using PawsOff.App.ViewModels;
using PawsOff.Core;
using PawsOff.Core.Catalog;
using PawsOff.Protection;

namespace PawsOff.Tests;

public sealed class ProgramRegistryTests : IDisposable
{
    private const string Usual = @"C:\Users\demo\AppData\Roaming\Telegram Desktop\tdata", Portable = @"D:\Portable\Telegram\tdata";
    private readonly string _path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
    private readonly DemoGuard _guard = new();
    private readonly CatalogEntry _telegram = ProgramCatalog.Load().Single(p => p.Id == "telegram");

    public ProgramRegistryTests()
    {
        foreach (var program in _guard.Programs.ToArray())
            _guard.Remove(program.Id);
    }

    private ProgramRegistry Registry(params string[] places) => new(_guard, _path,
        _ => new([new FoundProgram(_telegram, @"C:\Telegram\Telegram.exe", [.. places.Select(p => new FoundData(p, FoundBy.UsualPlace))])], []));

    public void Dispose() => File.Delete(_path);

    [Theory]
    [InlineData("battlenet", @"C:\Users\demo\AppData\Roaming\Battle.net", NoGuard.Registry)]
    [InlineData("putty", null, NoGuard.Registry)]
    [InlineData("winscp", null, NoGuard.Registry)]
    [InlineData("winscp", @"D:\WinSCP\WinSCP.ini", null)] // portable, реестра не касается
    [InlineData("epic", @"C:\Users\demo\AppData\Local\EpicGamesLauncher\Saved", null)]
    public void Card_says_honestly_why_it_cannot_be_guarded(string id, string? place, NoGuard? why)
    {
        var entry = ProgramCatalog.Load().Single(p => p.Id == id);
        var card = Assert.Single(new ProgramRegistry(_guard, _path, _ => new([new FoundProgram(entry, @"C:\p.exe", place is null ? [] : [new FoundData(place, FoundBy.UsualPlace)])], [])).Get("u", true).Programs);
        Assert.Equal((why, false), (card.Barrier, card.CanChoose));
    }

    [Fact]
    public void Every_copy_is_a_card_of_its_own()
    {
        var registry = Registry(Usual, Portable);
        var cards = registry.Get("u", true).Programs;

        Assert.Equal(["telegram", cards[1].Id], cards.Select(c => c.Id));
        Assert.NotEqual("telegram", cards[1].Id);
        Assert.All(cards, c => Assert.Equal(ProgramChoice.Undecided, c.Choice));
        Assert.True(registry.Guard("u", cards[1].Id).Success);
        Assert.Equal(Portable, _guard.Programs.Single().DataPath);
        Assert.Equal([ProgramChoice.Undecided, ProgramChoice.Guard], registry.Get("u", false).Programs.Select(c => c.Choice));
    }

    [Fact]
    public void Guarded_copy_the_search_cannot_see_is_still_a_copy_and_comes_back_after_a_refusal()
    {
        var id = Registry(Usual, Portable).Get("u", true).Programs[1].Id;
        Assert.True(Registry(Usual, Portable).Guard("u", id).Success);

        // Папка закрыта, поиск в неё не заглянул.
        var registry = new ProgramRegistry(_guard, _path, _ => new([new FoundProgram(_telegram, null,
            [.. new[] { Usual, Portable }.Where(p => _guard.Programs.All(g => g.DataPath != p)).Select(p => new FoundData(p, FoundBy.UsualPlace))])], []));
        Assert.Equal([false, true], registry.Get("u", true).Programs.Select(c => c.Copy));
        Assert.True(registry.Skip("u", [id]).Success);
        Assert.Equal([ProgramChoice.Undecided, ProgramChoice.Skip], registry.Get("u", false).Programs.Select(c => c.Choice));
    }

    [Fact]
    public void Copy_found_only_while_it_was_running_does_not_vanish_after_a_refusal()
    {
        var running = true;
        ProgramRegistry Fresh() => new(_guard, _path, _ => new(running ? [new FoundProgram(_telegram, @"C:\Telegram\Telegram.exe",
            [new(Usual, FoundBy.UsualPlace), new(Portable, FoundBy.UsualPlace)])] : [], []), recognize: (_, path) => path == Portable ? _telegram : null);
        var registry = Fresh();
        var id = registry.Get("u", true).Programs[1].Id;
        Assert.True(registry.Guard("u", id).Success);
        running = false;

        registry = Fresh();
        Assert.True(registry.Skip("u", [id]).Success);
        var card = Assert.Single(registry.Get("u", true).Programs);
        Assert.Equal((id, ProgramChoice.Skip), (card.Id, card.Choice));
    }

    [Fact]
    public void Copy_from_the_drives_is_checked_remembered_and_never_takes_the_place_of_the_program()
    {
        const string stray = @"E:\old\tdata";
        ProgramRegistry Fresh() => new(_guard, _path, _ => new([], []), recognize: (user, path) => user == "u" && path == stray ? _telegram : null);
        var registry = Fresh();
        registry.Get("u", true);
        registry.Learn("u", [stray, @"C:\Windows", stray]);

        var card = Assert.Single(registry.Get("u", false).Programs);
        Assert.True(card.Copy);
        Assert.NotEqual("telegram", card.Id);
        Assert.Equal([stray], card.Places);
        Assert.Equal(card.Id, Assert.Single(Fresh().Get("u", true).Programs).Id);
        Assert.Empty(Fresh().Get("другой", true).Programs);
    }

    [Fact]
    public void Forgotten_data_of_a_program_that_is_not_installed_is_a_copy_too()
    {
        var firefox = ProgramCatalog.Load().Single(p => p.Id == "firefox");
        var registry = new ProgramRegistry(_guard, _path, _ => new([], []), recognize: (_, _) => firefox);
        registry.Get("u", true);
        registry.Learn("u", [@"E:\old\k3x1.default"]);

        Assert.True(Assert.Single(registry.Get("u", false).Programs).Copy);
    }

    [Fact]
    public void Refusal_belongs_to_the_user_and_the_folder_and_survives_a_restart()
    {
        Assert.True(Registry(Usual).Skip("u", ["telegram"]).Success);

        Assert.Equal(ProgramChoice.Skip, Registry(Usual).Get("u", true).Programs.Single().Choice);
        Assert.Equal(ProgramChoice.Undecided, Registry(Portable).Get("u", true).Programs.Single().Choice);
        Assert.Equal(ProgramChoice.Undecided, Registry(Usual).Get("other", true).Programs.Single().Choice);
        Assert.True(Registry(Usual).Guard("u", "telegram").Success);
        _guard.Remove("telegram");
        Assert.Equal(ProgramChoice.Undecided, Registry(Usual).Get("u", true).Programs.Single().Choice);
    }

    [Fact]
    public void Unknown_program_and_wrong_pin_change_nothing()
    {
        var registry = Registry(Usual);
        Assert.False(registry.Guard("u", @"..\evil").Success);
        Assert.True(registry.Guard("u", "telegram").Success);

        var file = _path + ".access";
        try
        {
            var access = new AccessGate(file);
            var created = access.SetPin(null, "2580963");
            access.ConfirmRecoveryKey(created.RecoveryKey!);
            using var host = new GuardHost(_guard, new Journal(_path + ".journal"), access: access) { Registry = registry };
            Assert.Equal(PinOutcome.Wrong, access.Allow(PinAction.Skip("telegram"), "0000").Outcome);
            Assert.False(host.Skip("u", ["telegram"]).Success);
            Assert.Single(_guard.Programs);
            Assert.False(host.Trust("telegram", ["A1"]).Success);
            // PIN верный, но такого плагина охрана не показывала.
            access.Allow(PinAction.Trust("telegram", ["A1"]), "2580963");
            Assert.False(host.Trust("telegram", ["A1"]).Success);
            Assert.False(host.Skip("u", ["telegram"]).Success);
            access.Allow(PinAction.Skip("telegram"), "2580963");
            Assert.True(host.Skip("u", ["telegram"]).Success);
            Assert.Empty(_guard.Programs);
        }
        finally
        {
            File.Delete(file);
            File.Delete(_path + ".journal");
        }
    }

    [Fact]
    public void Vault_stays_on_the_same_drive()
    {
        var system = Path.GetPathRoot(Environment.SystemDirectory)!;
        Assert.Equal(Path.Combine(system, "ProgramData", "PawsOff", "vaults", "x"),
            VaultTake.Place(system + @"Users\demo\tdata", "x", Path.Combine(system, "ProgramData", "PawsOff")), ignoreCase: true);
        Assert.Null(VaultTake.Place(@"\\server\share\tdata", "x", @"C:\ProgramData\PawsOff"));
    }

    [Fact]
    public async Task Failed_guard_says_why_and_keeps_the_choice()
    {
        var model = new ProgramsViewModel(_ => Task.FromResult(new GuardActionResult(false, GuardProblem.BadSignature)));
        model.Load(Registry(Usual).Get("u", true), new Dictionary<string, ProtectedProgramState>());
        await model.GuardAsync("telegram");

        Assert.False(model.Page!.IsGuard);
        Assert.Contains(model.Page.Facts, f => f.Value == ProgramsViewModel.ProblemText(GuardProblem.BadSignature));
        Assert.Equal("telegram", Assert.Single(model.Undecided).Id);
    }

    [Fact]
    public void Marked_programs_go_to_one_pin_together()
    {
        IReadOnlyList<SkipItem>? asked = null;
        var model = new ProgramsViewModel(null, items => asked = items);
        var registry = Registry(Usual, Portable);
        model.Load(registry.Get("u", true), new Dictionary<string, ProtectedProgramState>());
        foreach (var program in model.Undecided.ToArray())
            model.Mark(program.Id);
        model.AskSkip();

        Assert.Equal(2, asked!.Count);
        registry.Skip("u", [.. asked.Select(a => a.Id)]);
        model.Load(registry.Get("u", false), new Dictionary<string, ProtectedProgramState>());
        Assert.False(model.HasMarked);
        Assert.Equal(2, model.SkippedCount);
    }
}
