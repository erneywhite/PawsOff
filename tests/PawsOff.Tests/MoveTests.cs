using PawsOff.Core;
using PawsOff.Core.Catalog;
using PawsOff.Hosting;
using PawsOff.Service;

namespace PawsOff.Tests;

public sealed class MoveTests : IDisposable
{
    private const string Usual = @"C:\Users\demo\AppData\Roaming\Telegram Desktop\tdata", Moved = @"D:\Telegram\tdata", Third = @"E:\Telegram\tdata";
    private readonly string _path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
    private readonly DemoGuard _guard = new();
    private readonly CatalogEntry _telegram = ProgramCatalog.Load().Single(p => p.Id == "telegram");
    private readonly List<string> _places = [Usual];

    public MoveTests()
    {
        foreach (var program in _guard.Programs.ToArray())
            _guard.Remove(program.Id);
    }

    public void Dispose() => File.Delete(_path);

    private ProgramRegistry Registry(Func<string, string, CatalogEntry?>? recognize = null) => new(_guard, _path,
        _ => new([new FoundProgram(_telegram, @"C:\Telegram\Telegram.exe", [.. _places.Select(p => new FoundData(p, FoundBy.NearProgram))])], []),
        recognize: recognize, hasData: _ => false);

    private ProgramRegistry Guarded(Func<string, string, CatalogEntry?>? recognize = null)
    {
        var registry = Registry(recognize);
        registry.Get("u", true);
        Assert.True(registry.Guard("u", "telegram").Success);
        return registry;
    }

    private static ProgramCard? Asked(ProgramRegistry registry) => registry.Get("u", false).Programs.SingleOrDefault(p => p.Move is not null);

    [Fact]
    public void New_folder_of_a_guarded_program_is_locked_first_and_asked_about_after()
    {
        var registry = Guarded();
        var told = new List<string>();
        registry.Changed += told.Add;
        registry.Check("u", ["telegram"]);
        Assert.Empty(told);

        _places.Add(Moved);
        registry.Check("u", ["telegram"]);

        Assert.Equal(["u"], told);
        Assert.Equal([Usual, Moved], _guard.Programs.Select(p => p.DataPath));
        var card = Asked(registry)!;
        Assert.Equal((Usual, Moved, false), (card.Move!.From, card.Move.To, card.Move.Left));
        // Вопрос переживает перезапуск службы и повторную проверку.
        var again = Registry();
        again.Check("u", ["telegram", card.Id]);
        Assert.Equal(card.Move, Asked(again)!.Move);

        again.KeepMove("u", card.Id);
        Assert.Null(Asked(again));
        Assert.Equal(2, _guard.Programs.Count);
        Assert.Null(Asked(Registry()));
    }

    [Fact]
    public void Put_back_unlocks_the_new_folder_and_never_takes_it_again()
    {
        var registry = Guarded();
        _places.Add(Moved);
        registry.Check("u", ["telegram"]);
        var id = Asked(registry)!.Id;

        Assert.True(registry.Skip("u", [id]).Success);
        registry.Check("u", ["telegram"]);

        Assert.Equal(Usual, Assert.Single(_guard.Programs).DataPath);
        Assert.Equal(ProgramChoice.Skip, registry.Get("u", false).Programs.Single(p => p.Id == id).Choice);
        // Передумал сам: это уже его решение, переспрашивать не о чем.
        Assert.True(registry.Guard("u", id).Success);
        Assert.Null(Asked(registry));
    }

    [Fact]
    public void What_was_there_before_or_belongs_to_nobody_is_left_alone()
    {
        _places.Add(Moved);
        var registry = Guarded();
        registry.Check("u", ["telegram"]);
        Assert.Single(_guard.Programs);

        // Telegram под охраной у другого пользователя.
        _places.Add(Third);
        registry.Check("u", []);
        Assert.Single(_guard.Programs);
        Assert.Null(Asked(registry));
    }

    [Fact]
    public void Folder_that_is_not_recognized_or_came_from_the_drives_is_not_a_move()
    {
        var registry = Guarded((_, path) => path == Third ? _telegram : null);
        _places.Add(Moved);
        registry.Check("u", ["telegram"]);
        Assert.Single(_guard.Programs);

        registry.Learn("u", [Third]);
        registry.Check("u", ["telegram"]);
        Assert.Single(_guard.Programs);
    }

    [Fact]
    public void One_question_at_a_time()
    {
        var registry = Guarded();
        _places.AddRange([Moved, Third]);
        registry.Check("u", ["telegram"]);

        Assert.Equal(2, _guard.Programs.Count);
        Assert.NotNull(Asked(registry));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void Rechecks_on_time_on_start_of_a_program_and_on_a_new_drive_but_not_on_pause()
    {
        var clock = new Clock();
        var around = new Surroundings(4, new HashSet<int>());
        var checks = 0;
        using var recheck = new Recheck(() => around, () => checks++, time: clock);

        int After(TimeSpan time)
        {
            clock.Now += time;
            var before = checks;
            recheck.Tick();
            return checks - before;
        }

        Assert.Equal(1, After(TimeSpan.Zero));
        Assert.Equal(0, After(TimeSpan.FromMinutes(14)));
        Assert.Equal(1, After(TimeSpan.FromMinutes(1)));

        around = around with { Running = new HashSet<int> { 7 } };
        Assert.Equal(1, After(Recheck.LookEvery));
        Assert.Equal(0, After(Recheck.LookEvery));
        Assert.Equal(1, After(Recheck.Settle));
        Assert.Equal(0, After(Recheck.LookEvery));

        // Вышли из программы: проверять нечего. Подключили диск: есть что.
        around = around with { Running = new HashSet<int>() };
        Assert.Equal(0, After(Recheck.LookEvery));
        around = around with { Drives = 12 };
        Assert.Equal(1, After(Recheck.LookEvery));

        recheck.Paused = true;
        Assert.Equal(0, After(TimeSpan.FromHours(1)));
        recheck.Paused = false;
        Assert.Equal(1, After(Recheck.LookEvery));
    }

    [Fact]
    public void Failed_check_does_not_stop_the_next_one()
    {
        var clock = new Clock();
        var (checks, told) = (0, 0);
        using var recheck = new Recheck(() => new(4, new HashSet<int>()), () =>
        {
            checks++;
            throw new IOException("нет");
        }, _ => told++, clock);
        recheck.Tick();
        clock.Now += Recheck.CheckEvery;
        recheck.Tick();
        Assert.Equal((2, 2), (checks, told));
    }
}
