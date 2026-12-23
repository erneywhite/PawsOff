using PawsOff.App.ViewModels;
using PawsOff.Core;

namespace PawsOff.Tests;

public class ReleaseGateTests
{
    private readonly FakeTime _time = new();

    [Fact]
    public void Opens_after_three_seconds_and_one_second_of_hover()
    {
        var gate = new ReleaseGate(_time);
        _time.Advance(10);
        Assert.False(gate.IsOpen);
        gate.SetHover(true);
        _time.Advance(0.9);
        Assert.False(gate.IsOpen);
        _time.Advance(0.1);
        Assert.True(gate.IsOpen);
        gate.SetHover(false);
        Assert.False(gate.IsOpen);
    }

    [Fact]
    public void Hover_alone_is_not_enough_before_three_seconds()
    {
        var gate = new ReleaseGate(_time);
        gate.SetHover(true);
        _time.Advance(2.9);
        Assert.False(gate.IsOpen);
        Assert.Equal(1, gate.SecondsLeft);
        _time.Advance(0.1);
        Assert.True(gate.IsOpen);
    }

    [Fact]
    public void Covering_the_window_restarts_the_countdown()
    {
        var gate = new ReleaseGate(_time);
        gate.SetHover(true);
        _time.Advance(5);
        gate.SetObscured(true);
        Assert.False(gate.IsOpen);
        gate.SetObscured(false);
        Assert.False(gate.IsOpen);
        Assert.Equal(3, gate.SecondsLeft);
        _time.Advance(3);
        Assert.True(gate.IsOpen);
    }
}

public class AlertViewModelTests
{
    private readonly FakeTime _time = new();
    private readonly List<(Guid Id, UserDecision Decision)> _sent = [];
    private GuardActionResult _answer = GuardActionResult.Ok;

    private AlertViewModel Create() => new(
        (id, decision) =>
        {
            _sent.Add((id, decision));
            return Task.FromResult(_answer);
        },
        new EventText(_ => null),
        _time);

    private void OpenGate(AlertViewModel model)
    {
        model.SetHover(true);
        _time.Advance(3);
        model.Tick();
    }

    [Fact]
    public async Task Release_does_nothing_until_the_gate_opens()
    {
        var model = Create();
        model.Update(Samples.Event());
        await model.ReleaseAsync();
        Assert.Empty(_sent);

        OpenGate(model);
        Assert.True(model.IsReleaseEnabled);
        await model.ReleaseAsync();
        Assert.Equal(UserDecision.ReleaseWithoutAccess, Assert.Single(_sent).Decision);
        Assert.False(model.HasAlert);
    }

    [Fact]
    public void New_alert_restarts_the_countdown_but_repeat_attempts_do_not()
    {
        var model = Create();
        var first = Samples.Event(pid: 1);
        model.Update(first);
        OpenGate(model);

        model.Update(first with { Attempts = 9 });
        Assert.True(model.IsReleaseEnabled);
        model.Update(Samples.Event(pid: 2));
        Assert.False(model.IsReleaseEnabled);
        Assert.Equal(first.Id, model.Current!.Id);
    }

    [Fact]
    public async Task Next_alert_is_protected_from_the_same_click()
    {
        var model = Create();
        model.Update(Samples.Event(pid: 1));
        var second = Samples.Event(pid: 2);
        model.Update(second);
        OpenGate(model);

        await model.ReleaseAsync();
        await model.ReleaseAsync();
        await model.QuarantineAsync();
        Assert.Single(_sent);
        Assert.Equal(second.Id, model.Current!.Id);

        _time.Advance(1);
        await model.QuarantineAsync();
        Assert.Equal((second.Id, UserDecision.Quarantine), _sent[^1]);
    }

    [Fact]
    public async Task Failed_decision_keeps_the_alert_but_escape_closes_it()
    {
        var model = Create();
        var entry = Samples.Event();
        model.Update(entry);
        _answer = new(false, "нет связи");

        await model.QuarantineAsync();
        Assert.True(model.HasAlert);
        Assert.NotEmpty(model.Message);

        await model.KeepFrozenAsync();
        Assert.False(model.HasAlert);
        Assert.Equal(UserDecision.KeepFrozen, _sent[^1].Decision);
        // Повторные отказы того же процесса окно не возвращают, а журнал может.
        model.Update(entry with { Attempts = 5 });
        Assert.False(model.HasAlert);
        model.Reopen(entry with { Decision = UserDecision.KeepFrozen });
        Assert.True(model.HasAlert);
    }

    [Fact]
    public void Unfrozen_and_decided_events_do_not_alert()
    {
        var model = Create();
        model.Update(Samples.Event(frozen: false));
        model.Update(Samples.Event() with { Decision = UserDecision.KeepFrozen });
        Assert.False(model.HasAlert);

        var entry = Samples.Event();
        model.Update(entry);
        model.Update(entry with { ProcessGone = true });
        Assert.True(model.Current!.ProcessGone);
        model.Update(entry with { Decision = UserDecision.Quarantine });
        Assert.False(model.HasAlert);
    }

    [Fact]
    public void Report_masks_the_user_name()
    {
        var entry = Samples.Event() with
        {
            Process = Samples.Process() with { ImagePath = @"C:\Users\Kate\Downloads\a.exe" },
            Files = [@"C:\Users\Kate\AppData\Roaming\Telegram Desktop\tdata\key_datas"],
        };

        var report = new EventText(_ => null).Report(entry, "Kate", "KATE-PC");

        Assert.DoesNotContain("Kate", report, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"C:\Users\***\Downloads\a.exe", report);
    }
}

public class ReleaseProgressTests
{
    [Fact]
    public void Fill_reaches_the_end_exactly_when_the_gate_opens()
    {
        var time = new FakeTime();
        var gate = new ReleaseGate(time);
        time.Advance(1);
        Assert.Equal(0, gate.Progress);

        // Навели на первой секунде: до конца первых трёх остаётся ещё две.
        gate.SetHover(true);
        time.Advance(1);
        Assert.Equal(0.5, gate.Progress, 3);
        Assert.False(gate.IsOpen);
        time.Advance(1);
        Assert.Equal(1, gate.Progress, 3);
        Assert.True(gate.IsOpen);

        // Увели и навели снова: теперь хватает секунды.
        gate.SetHover(false);
        Assert.Equal(0, gate.Progress);
        gate.SetHover(true);
        time.Advance(0.5);
        Assert.Equal(0.5, gate.Progress, 3);

        gate.SetObscured(true);
        Assert.Equal(0, gate.Progress);
    }
}
