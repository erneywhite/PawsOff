using PawsOff.App;
using PawsOff.App.Backend;
using PawsOff.App.ViewModels;
using PawsOff.Core;
using PawsOff.Core.Catalog;

namespace PawsOff.Tests;

/// <summary>Окна закрыты, а программа осталась в фоне и держит папку.</summary>
[Collection("Loc")]
public class HiddenProgramTests
{
    private sealed class Restarter : IProgramRestart
    {
        public bool Hidden { get; set; }
        public bool Known { get; set; }
        public Func<bool> Quit { get; set; } = () => true;
        public int Started { get; private set; }
        public bool Knows(ProgramCard card) => Known || Hidden;
        public bool IsHidden(ProgramCard card) => Hidden;
        public Task<Action?> QuitAsync(ProgramCard card) => Task.FromResult<Action?>(Quit() ? () => Started++ : null);
    }

    private readonly Restarter _restart = new();
    private readonly ProgramsViewModel _model;

    public HiddenProgramTests()
    {
        Loc.Use("ru");
        _model = new(restart: _restart) { CloseTimeout = TimeSpan.FromMilliseconds(200) };
    }

    internal static void Load(ProgramsViewModel model, bool open, ProgramKind kind = ProgramKind.Browser, string? openAs = null)
    {
        ProgramCard card = new("edge", "Microsoft Edge", kind, ProtectionLevel.Must, true, false, "Microsoft Corporation",
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", [@"C:\Users\demo\AppData\Local\Microsoft\Edge\User Data"], null, ProgramChoice.Guard, null);
        ProtectedProgramState state = new(card.Id, card.Name, kind, open ? ProtectionStatus.Off : ProtectionStatus.Protected, card.Places[0], card.Publisher, open ? GuardProblem.Running : null) { OpenAs = openAs };
        model.Load(new([card], [], [state]), new Dictionary<string, ProtectedProgramState> { [card.Id] = state });
    }

    [Fact]
    public async Task Page_notices_when_the_last_window_closes()
    {
        Load(_model, open: true);
        await _model.LookAsync();
        Assert.False(_model.Page!.HasRestart);
        Assert.Equal(Loc.T("Page_Waits"), _model.Page.Status);

        _restart.Hidden = true;
        await _model.LookAsync();
        Assert.True(_model.Page.HasRestart);
        Assert.Equal(Loc.T("Page_Hidden"), _model.Page.Status);
        Assert.Contains(_model.Page.Facts, f => f.Value == Loc.T("Problem_Hidden"));

        _restart.Hidden = false;
        await _model.LookAsync();
        Assert.False(_model.Page.HasRestart);
    }

    [Fact]
    public async Task Restart_locks_the_folder_and_brings_the_program_back()
    {
        Load(_model, open: true);
        _restart.Hidden = true;
        await _model.LookAsync();
        _restart.Quit = () =>
        {
            Assert.Equal(Loc.T("Page_Restarting"), _model.Page!.Status);
            Assert.False(_model.Page.HasRestart);
            Load(_model, open: false);
            return true;
        };
        await _model.RestartAsync();
        Assert.Equal(1, _restart.Started);
        Assert.Equal(Loc.T("Page_Guarded"), _model.Page!.Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Failure_is_told_and_forgotten_once_the_folder_is_locked(bool quits)
    {
        Load(_model, open: true);
        _restart.Hidden = true;
        await _model.LookAsync();
        _restart.Quit = () => quits;
        await _model.RestartAsync();
        // Выключили сами, значит, и запускаем обратно, даже если папка не закрылась.
        Assert.Equal(quits ? 1 : 0, _restart.Started);
        Assert.True(_model.Page!.HasRestart);
        var say = Loc.T(quits ? "Restart_NotLocked" : "Restart_Failed");
        Assert.Contains(_model.Page.Facts, f => f.Value == say);
        Load(_model, open: false);
        Assert.DoesNotContain(_model.Page.Facts, f => f.Value == say);
    }

    [Fact]
    public async Task Unexpected_error_does_not_leave_the_page_restarting()
    {
        Load(_model, open: true);
        _restart.Hidden = true;
        await _model.LookAsync();
        _restart.Quit = () => throw new InvalidOperationException();
        await _model.RestartAsync();
        Assert.True(_model.Page!.HasRestart);
        Assert.Contains(_model.Page.Facts, f => f.Value == Loc.T("Restart_Failed"));
    }

    [Fact]
    public async Task Discord_is_warned_about_a_call()
    {
        Load(_model, open: true, ProgramKind.Discord);
        _restart.Hidden = true;
        await _model.LookAsync();
        Assert.Equal(Loc.T("Restart_SayCall"), _model.Page!.RestartSay);
    }

    [Fact]
    public void Restart_is_offered_only_for_the_program_itself()
    {
        _restart.Known = true;
        Load(_model, open: true, ProgramKind.Telegram);
        Assert.Equal(Loc.T("Restart_Say"), _model.Page!.RestartSay);
        Load(_model, open: true, ProgramKind.Telegram, openAs: "Kotatogram");
        Assert.False(_model.Page.HasRestart);
        Load(_model, open: false, ProgramKind.Telegram);
        Assert.False(_model.Page.HasRestart);
    }

    [Fact]
    public void Program_with_no_processes_is_not_hidden()
    {
        Assert.False(ProgramExit.IsHidden(new("edge", "Edge", ProgramKind.Browser, [])));
        // Процесс тестов без окна, но и не Chromium.
        Assert.False(ProgramExit.IsHidden(new("edge", "Edge", ProgramKind.Browser, [Environment.ProcessId])));
    }
}
