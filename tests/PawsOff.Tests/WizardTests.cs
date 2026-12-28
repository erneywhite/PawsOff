using PawsOff.App.Backend;
using PawsOff.App.ViewModels;
using PawsOff.Core;
using PawsOff.Core.Catalog;

namespace PawsOff.Tests;

[Collection("Loc")]
public sealed class WizardTests
{
    private const string Usual = @"C:\Users\demo\AppData\Roaming\Telegram Desktop\tdata";
    private const string Pin = "4826", Key = "7K2M-9XQ4-C0TW-H8VN-3JRA-E5ZD-1BGS";

    /// <summary>Служба и компьютер понарошку.</summary>
    private sealed class World : IProgramRestart, PawsOff.App.Backend.IHelloClient
    {
        public WizardViewModel Wizard { get; }
        public List<string> Calls { get; } = [];
        public ProgramList List { get; set; } = new([Card("telegram", Usual), Card("epic", @"C:\e", ProtectionLevel.Optional)], [], []);
        public HashSet<string> Running { get; } = [];
        public HashSet<string> Stubborn { get; } = [];
        public DiskFindings Found { get; set; } = new([], []);
        public TaskCompletionSource? Sweeping { get; set; }
        public bool Silent { get; set; }

        public World() => Wizard = new(new(
            () => { if (!Silent) Wizard!.Load(List); },
            async (known, _, ct) =>
            {
                Calls.Add("sweep " + string.Join(",", known));
                if (Sweeping is { } wait)
                    await wait.Task.WaitAsync(ct);
                return Found;
            },
            paths =>
            {
                Calls.Add("places " + string.Join(",", paths));
                List = List with { Programs = [.. List.Programs, .. paths.Select(p => Card("copy", p) with { Copy = true })] };
                Wizard!.Load(List);
                return Task.FromResult(GuardActionResult.Ok);
            },
            pin => Task.FromResult(new PinResult(PinOutcome.Ok, RecoveryKey: Key)),
            key => Task.FromResult(new PinResult(key == Key ? PinOutcome.Ok : PinOutcome.Wrong)),
            id =>
            {
                Calls.Add("guard " + id);
                Tell(id, Running.Contains(id) ? ProtectionStatus.Off : ProtectionStatus.Protected, Running.Contains(id) ? GuardProblem.Running : null);
                return Task.FromResult(GuardActionResult.Ok);
            },
            (ids, pin) =>
            {
                Calls.Add($"skip {string.Join(",", ids)} {pin}");
                return Task.FromResult(new PinResult(PinOutcome.Ok));
            },
            this, this)) { Pace = TimeSpan.Zero, CloseTimeout = TimeSpan.FromMilliseconds(200) };

        public static ProgramCard Card(string id, string place, ProtectionLevel level = ProtectionLevel.Must) =>
            new(id, id, ProgramKind.Telegram, level, true, false, "P", @"C:\x.exe", [place], null, ProgramChoice.Undecided, null);

        public void Tell(string id, ProtectionStatus status, string? problem = null) =>
            Wizard.UpdateProgram(new(id, id, ProgramKind.Telegram, status, "", null, problem));

        public bool Hello { get; set; }
        public PinOutcome HelloAnswer { get; set; } = PinOutcome.Ok;
        public Task<bool> CanHelloAsync() => Task.FromResult(Hello);

        public Task<PinResult> TurnHelloOnAsync(string pin)
        {
            Calls.Add("hello " + pin);
            return Task.FromResult(new PinResult(HelloAnswer));
        }

        public bool Knows(ProgramCard card) => true;

        public Task<Action?> QuitAsync(ProgramCard card)
        {
            Calls.Add("quit " + card.Id);
            if (Stubborn.Contains(card.Id))
                return Task.FromResult<Action?>(null);
            Tell(card.Id, ProtectionStatus.Protected);
            return Task.FromResult<Action?>(() => Calls.Add("start " + card.Id));
        }

        public async Task GoTo(WizardStep step)
        {
            while (Wizard.Step != step)
            {
                await (Wizard.Step switch
                {
                    WizardStep.Pin => Wizard.NextAsync(Pin, Pin),
                    WizardStep.Check => Wizard.NextAsync(Key),
                    _ => Wizard.NextAsync(),
                });
            }
        }
    }

    public WizardTests() => App.Loc.Use("ru");

    [Fact]
    public async Task Nothing_is_guarded_until_the_key_is_checked_and_then_only_what_was_chosen()
    {
        var world = new World();
        await world.GoTo(WizardStep.Check);
        Assert.DoesNotContain(world.Calls, c => c.StartsWith("guard", StringComparison.Ordinal));
        await world.Wizard.NextAsync("не тот");
        Assert.Equal(WizardStep.Check, world.Wizard.Step);
        Assert.NotEmpty(world.Wizard.Problem);

        await world.Wizard.NextAsync(Key);

        Assert.Equal(["guard telegram"], world.Calls.Skip(1));
        Assert.Equal("Не решено: epic", world.Wizard.UndecidedText);
        Assert.True(world.Wizard is { HasStamp: true, IsAllGuarded: true, IsAsking: false, StampTime.Length: > 0 });
        Assert.Null(world.Wizard.RecoveryKey);
    }

    [Theory]
    [InlineData(true, true, PinOutcome.Ok, "Wiz_HelloOn")]
    [InlineData(true, true, PinOutcome.HelloRefused, "Wiz_HelloFailed")]
    [InlineData(true, false, PinOutcome.Ok, null)]
    [InlineData(false, true, PinOutcome.Ok, null)]
    public async Task Hello_is_turned_on_after_the_programs_are_guarded(bool can, bool use, PinOutcome answer, string? said)
    {
        var world = new World { Hello = can, HelloAnswer = answer };
        await world.GoTo(WizardStep.Pin);
        Assert.Equal(can, world.Wizard.CanHello);
        world.Wizard.UseHello = use;
        await world.GoTo(WizardStep.Guard);

        Assert.Equal(said is null ? ["guard telegram"] : ["guard telegram", "hello " + Pin], world.Calls.Skip(1));
        Assert.Equal(said is null ? "" : App.Loc.T(said), world.Wizard.HelloText);
        // Отказ от Hello охране не мешает.
        Assert.True(world.Wizard.IsAllGuarded);
    }

    [Fact]
    public async Task Copies_from_the_drives_are_told_to_the_service_and_wait_for_a_decision()
    {
        var telegram = ProgramCatalog.Load().Single(p => p.Id == "telegram");
        var world = new World { Found = new([(telegram, @"D:\old\tdata")], [new(@"D:\k\id_rsa", KeyKind.Ssh, false)]) };
        await world.GoTo(WizardStep.Found);
        Assert.Equal("Нашёл 2 программы с данными входа, 1 старую копию и 1 ключ", world.Wizard.FoundText);
        await world.GoTo(WizardStep.Copies);

        var copy = Assert.Single(world.Wizard.Copies.OfType<ChoiceRow>());
        Assert.Null(copy.Choice);
        Assert.Single(world.Wizard.Copies.OfType<KeyRow>());
        copy.Choice = ChoiceRow.No;
        await world.GoTo(WizardStep.Guard);

        Assert.Equal(["sweep " + Usual + @",C:\e", @"places D:\old\tdata", "skip copy " + Pin, "guard telegram"], world.Calls);
    }

    [Fact]
    public async Task Running_program_is_asked_about_then_restarted_after_its_folder_is_locked()
    {
        var world = new World();
        world.Running.Add("telegram");
        await world.GoTo(WizardStep.Guard);
        Assert.True(world.Wizard is { IsAsking: true, CanRestart: true, HasStamp: false, HasNext: false });

        await world.Wizard.RestartAsync();

        Assert.Equal(["quit telegram", "start telegram"], world.Calls[^2..]);
        Assert.True(world.Wizard.IsAllGuarded);
    }

    [Fact]
    public async Task Program_that_does_not_quit_is_left_alone_and_locked_once_the_person_quits_it()
    {
        var world = new World();
        world.Running.Add("telegram");
        world.Stubborn.Add("telegram");
        await world.GoTo(WizardStep.Guard);
        await world.Wizard.RestartAsync();
        Assert.Equal(OpState.Stuck, world.Wizard.Rows.Single().State);
        Assert.Equal("quit telegram", world.Calls[^1]);
        Assert.False(world.Wizard.HasStamp);

        world.Wizard.SelfClose();
        Assert.Equal(OpState.Self, world.Wizard.Rows.Single().State);
        world.Tell("telegram", ProtectionStatus.Protected);
        Assert.True(world.Wizard.IsAllGuarded);
    }

    [Fact]
    public async Task Postponed_program_gives_no_stamp_and_an_error_is_said_out_loud()
    {
        var world = new World();
        world.Running.Add("telegram");
        await world.GoTo(WizardStep.Guard);
        world.Wizard.Later();
        Assert.False(world.Wizard.HasStamp);
        Assert.Equal("Охрана ещё не включена", world.Wizard.Title);
        world.Tell("telegram", ProtectionStatus.Error, GuardProblem.NoDriver);
        Assert.Equal(OpState.Fail, world.Wizard.Rows.Single().State);
        Assert.True(world.Wizard.Rows.Single().HasHint);
    }

    [Fact]
    public async Task Bad_pins_stay_on_the_step()
    {
        var world = new World();
        await world.GoTo(WizardStep.Pin);
        foreach (var (first, second, field) in new[] { ("12", "12", 0), ("1234", "1234", 0), (Pin, "7392", 1) })
        {
            await world.Wizard.NextAsync(first, second);
            Assert.Equal((WizardStep.Pin, field), (world.Wizard.Step, world.Wizard.BadField));
            Assert.NotEmpty(world.Wizard.Problem);
        }
    }

    [Fact]
    public async Task Search_can_be_stopped_and_started_again()
    {
        var world = new World { Sweeping = new() };
        await world.Wizard.NextAsync();
        var first = world.Wizard.NextAsync();
        Assert.True(world.Wizard is { Step: WizardStep.Search, CanNext: false });
        world.Wizard.Back();
        await first;
        Assert.Equal(WizardStep.Consent, world.Wizard.Step);

        world.Sweeping = null;
        await world.Wizard.NextAsync();
        Assert.Equal(WizardStep.Found, world.Wizard.Step);
    }

    [Fact]
    public async Task Search_waits_for_the_service_to_come_back()
    {
        var world = new World { Silent = true };
        await world.Wizard.NextAsync();
        var search = world.Wizard.NextAsync();
        Assert.Empty(world.Calls);
        world.Wizard.Load(world.List);
        await search;
        Assert.Equal(WizardStep.Found, world.Wizard.Step);
    }

    [Fact]
    public async Task Closing_asks_until_the_pin_works_and_just_closes_after()
    {
        var world = new World();
        var (closed, finished) = (0, new List<bool>());
        world.Wizard.Closed += () => closed++;
        world.Wizard.Finished += finished.Add;
        await world.GoTo(WizardStep.Choose);
        world.Wizard.Quit();
        Assert.True(world.Wizard.IsQuitting);
        world.Wizard.Leave();
        Assert.Equal(1, closed);

        foreach (var row in world.Wizard.Table.OfType<ChoiceRow>())
            row.Choice = ChoiceRow.No;
        await world.GoTo(WizardStep.Guard);
        Assert.Equal("Охранять пока нечего", world.Wizard.Title);
        world.Wizard.Quit();
        Assert.Equal([true], finished);
    }

    [Fact]
    public void Drive_progress_never_goes_back_and_ends_at_the_whole()
    {
        var files = new FakeFileSystem();
        for (var i = 0; i < 40; i++)
            files.File($@"D:\a{i % 5}\b{i % 7}\c{i}\x.txt");
        var seen = new List<double>();
        DiskSweep.Run(["C:", "D:"], new DiskSearch(files, []), [@"D:\a1"], new Steps(s => seen.Add(s.Drives.Sum(d => d.Part))), default);

        Assert.Equal(seen.Order(), seen);
        Assert.Equal(2, seen[^1], 6);
    }

    private sealed class Steps(Action<SweepState> tell) : IProgress<SweepState>
    {
        public void Report(SweepState value) => tell(value);
    }

    [Theory]
    [InlineData("\"C:\\Program Files\\T.exe\" -workdir \"D:\\Мой\"", "-workdir \"D:\\Мой\"")]
    [InlineData("\"C:\\T.exe\"", "")]
    [InlineData("C:\\T.exe -autostart", "-autostart")]
    [InlineData("\"C:\\T.exe\" -- \"tg://resolve?domain=x\"", "")]
    public void Restart_keeps_the_arguments_but_not_the_link(string line, string expected) =>
        Assert.Equal(expected, ProgramRestart.Tail(line));
}
