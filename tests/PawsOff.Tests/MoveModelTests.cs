using PawsOff.App;
using PawsOff.App.Backend;
using PawsOff.App.ViewModels;
using PawsOff.Core;
using PawsOff.Core.Catalog;

namespace PawsOff.Tests;

public sealed class MoveModelTests
{
    private const string Was = @"C:\Users\demo\AppData\Roaming\Telegram Desktop\tdata", Now = @"D:\Telegram\tdata";

    private sealed class Restarter : IProgramRestart
    {
        public Func<Task<bool>> Quit { get; set; } = () => Task.FromResult(true);
        public int Started { get; private set; }
        public bool Knows(ProgramCard card) => true;
        public async Task<Action?> QuitAsync(ProgramCard card) => await Quit() ? () => Started++ : null;
    }

    private static ProtectedProgramState State(bool open, string? problem = null) => new("new", "Telegram Desktop", ProgramKind.Telegram,
        problem is not null ? ProtectionStatus.Error : open ? ProtectionStatus.Off : ProtectionStatus.Protected, Now, "Telegram FZ-LLC", problem ?? (open ? GuardProblem.Running : null));

    internal static ProgramList List(string name, bool open, string? problem = null, bool asked = true)
    {
        ProgramCard Card(string id, string place, DataMove? move) => new(id, name, ProgramKind.Telegram, ProtectionLevel.Must, true, id == "new",
            "Telegram FZ-LLC", null, [place], null, ProgramChoice.Guard, null) { Move = move };
        return new([Card("telegram", Was, null), Card("new", Now, asked ? new("new", Was, Now, Samples.Start, Left: open) : null)], [],
            [new("telegram", name, ProgramKind.Telegram, ProtectionStatus.Protected, Was, "Telegram FZ-LLC", null), State(open, problem) with { Name = name }]);
    }

    /// <summary>Модель на нужном шаге: для снимков.</summary>
    internal static MoveViewModel At(MoveStep step, string name)
    {
        var restart = new Restarter { Quit = () => step == MoveStep.Restart ? new TaskCompletionSource<bool>().Task : Task.FromResult(step != MoveStep.Stuck) };
        var model = new MoveViewModel(_ => Task.FromResult(GuardActionResult.Ok), _ => { }, restart);
        model.Load(List(name, step is not (MoveStep.Ask or MoveStep.Fail), step == MoveStep.Fail ? GuardProblem.NoDriver : null));
        if (step == MoveStep.Self)
            model.SelfClose();
        else if (step is MoveStep.Restart or MoveStep.Stuck)
            _ = model.MainAsync();
        else if (step == MoveStep.Done)
        {
            restart.Quit = () =>
            {
                model.UpdateProgram(State(open: false));
                return Task.FromResult(true);
            };
            _ = model.MainAsync();
        }

        return model;
    }

    [Fact]
    public async Task Agreement_is_sent_once_and_the_question_goes_away()
    {
        var kept = new List<string>();
        var model = new MoveViewModel(id =>
        {
            kept.Add(id);
            return Task.FromResult(GuardActionResult.Ok);
        }, _ => { }, new Restarter());
        model.Load(List("Telegram Desktop", open: false));
        Assert.True(model is { HasMove: true, Step: MoveStep.Ask, IsLocked: true });
        await model.MainAsync();
        Assert.False(model.HasMove);
        Assert.Equal(["new"], kept);
    }

    [Fact]
    public async Task No_link_leaves_the_question_and_says_why()
    {
        var model = new MoveViewModel(_ => Task.FromResult(new GuardActionResult(false, "нет связи")), _ => { }, new Restarter());
        model.Load(List("Telegram Desktop", open: false));
        await model.MainAsync();
        Assert.True(model.HasMove);
        Assert.Equal("нет связи", model.Note);
    }

    [Fact]
    public async Task Open_program_is_restarted_and_started_again_even_if_the_folder_stayed_open()
    {
        var restart = new Restarter();
        var model = new MoveViewModel(_ => Task.FromResult(GuardActionResult.Ok), _ => { }, restart) { CloseTimeout = TimeSpan.Zero };
        model.Load(List("Telegram Desktop", open: true));
        Assert.Equal(MoveStep.Open, model.Step);
        await model.MainAsync();
        Assert.Equal((MoveStep.Stuck, 1), (model.Step, restart.Started));

        restart.Quit = () =>
        {
            model.UpdateProgram(State(open: false));
            return Task.FromResult(true);
        };
        await model.RestartAsync();
        Assert.Equal((MoveStep.Done, 2), (model.Step, restart.Started));
        await model.KeepAsync();
        Assert.False(model.HasMove);
    }

    [Fact]
    public void Quitting_by_hand_locks_the_folder_and_the_question_stays()
    {
        var model = At(MoveStep.Stuck, "Telegram Desktop");
        model.SelfClose();
        Assert.Equal(MoveStep.Self, model.Step);
        model.UpdateProgram(State(open: false));
        Assert.True(model is { HasMove: true, Step: MoveStep.Ask });
    }

    [Fact]
    public void Later_hides_the_alert_but_not_the_question_in_programs()
    {
        var model = At(MoveStep.Ask, "Telegram Desktop");
        model.Later();
        Assert.False(model.HasMove);
        model.Load(List("Telegram Desktop", open: false));
        Assert.False(model.HasMove);

        var programs = new ProgramsViewModel();
        programs.Load(List("Telegram Desktop", open: false), new Dictionary<string, ProtectedProgramState>());
        Assert.Equal("new", Assert.Single(programs.Moved).Id);
    }

    [Fact]
    public async Task Programs_tab_answers_the_same_question()
    {
        var (kept, skipped) = (new List<string>(), new List<SkipItem>());
        var programs = new ProgramsViewModel(_ => throw new InvalidOperationException(), skipped.AddRange, keep: id =>
        {
            kept.Add(id);
            return Task.FromResult(GuardActionResult.Ok);
        });
        programs.Load(List("Telegram Desktop", open: false), new Dictionary<string, ProtectedProgramState>());
        programs.Select("new");
        Assert.True(programs.Page is { IsGuard: false, IsSkip: false, HasChoice: true });

        // Отметил отказ и передумал: это ещё не ответ.
        programs.Mark("new");
        await programs.GuardAsync("new");
        Assert.Empty(kept);
        await programs.GuardAsync("new");
        Assert.Equal(["new"], kept);

        programs.Mark("new");
        programs.AskSkip();
        Assert.Equal("new", Assert.Single(skipped).Id);
    }

    [Fact]
    public void Answer_given_elsewhere_closes_the_alert()
    {
        var model = At(MoveStep.Ask, "Telegram Desktop");
        model.Load(List("Telegram Desktop", open: false, asked: false));
        Assert.False(model.HasMove);
        model.Load(List("Telegram Desktop", open: false));
        Assert.True(model.HasMove);
        model.Forget();
        Assert.False(model.HasMove);
    }
}
