using System.Collections.Concurrent;
using System.IO.Pipes;
using PawsOff.Core;
using PawsOff.Ipc;
using PawsOff.Protection;
using PawsOff.Service;

namespace PawsOff.Tests;

/// <summary>Служба и страж в разных процессах: что будет с PIN, отказами и замороженными, если один из них исчез.</summary>
public sealed class GuardLinkTests : IDisposable
{
    private sealed class FakeGuard : IVaultGuard
    {
        public event Action<DenialAttempt>? Denied;
        public event Action<ProcessKey>? ProcessExited;
        public event Action<ProtectedProgramState>? ProgramChanged;
        public List<ProtectedProgramState> List { get; } = [];
        public IReadOnlyList<ProtectedProgramState> Programs => [.. List];
        public GuardSettings Settings { get; } = new();
        public VaultMap Vaults => new([.. List.Select(p => new VaultPlace(p.Id, p.DataPath, @"C:\real\" + p.Id, "a.exe", "S-1", true, true))]);
        public bool Paused;
        public ProcessKey? Accused;
        public GuardActionResult Accuse(ProcessKey process, DenialReason reason = DenialReason.KilledGuard)
        {
            Accused = process;
            return Refuse ? new(false, GuardProblem.Unknown) : GuardActionResult.Ok;
        }

        public GuardActionResult Add(GuardRequest r)
        {
            Slow.Wait(5000);
            List.Add(new(r.Id, r.Id, ProgramKind.Telegram, ProtectionStatus.Protected, r.DataPath, null, null));
            ProgramChanged?.Invoke(List[^1]);
            return GuardActionResult.Ok;
        }

        public GuardActionResult Remove(string id) => new(List.RemoveAll(p => p.Id == id) > 0);
        public bool Refuse;
        public string? Cleared;
        public GuardActionResult Clear(string id)
        {
            Cleared = id;
            return GuardActionResult.Ok;
        }

        public bool Answers { get; set; } = true;
        public ManualResetEventSlim Slow { get; } = new(true);
        public IReadOnlyList<ProcessKey> Frozen { get; set; } = [];
        public event Action<DecoyInfo>? DecoysChanged;
        public DecoyInfo Decoys { get; private set; } = DecoyInfo.None;
        public GuardActionResult SetDecoys(bool on)
        {
            Decoys = new(on, on ? [new("exodus", @"C:\u\Exodus")] : []);
            DecoysChanged?.Invoke(Decoys);
            return GuardActionResult.Ok;
        }

        public bool SetPaused(bool paused)
        {
            Paused = paused;
            return true;
        }

        public Task<GuardActionResult> ApplyAsync(ProcessKey process, UserDecision decision, CancellationToken ct = default) => Task.FromResult(GuardActionResult.Ok);
        public void Start() { }
        public void Dispose() { }
        public void Deny(DenialAttempt a) => Denied?.Invoke(a);
        public void Exit(ProcessKey k) => ProcessExited?.Invoke(k);
    }

    private sealed class Verdict(bool allow) : IClientVerifier
    {
        public bool Verify(NamedPipeServerStream pipe) => allow;
    }

    private const string Good = "6294";
    private readonly TempFolder _folder = new();
    private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(30));
    private readonly string _name = "PawsOff.test." + Guid.NewGuid().ToString("N");
    private readonly FakeTime _time = new();
    private int _forged;
    private readonly FakeGuard _fake = new();
    private readonly AccessGate _access;
    private readonly GuardServer _server;
    private readonly List<RemoteGuard> _remotes = [];
    private Task _serving = Task.CompletedTask;

    public GuardLinkTests()
    {
        _access = new(_folder.File("access.json"), _time, iterations: 1000);
        _access.ConfirmRecoveryKey(_access.SetPin(null, Good).RecoveryKey!);
        _server = new(_fake, _access, new Verdict(true), _name, time: _time);
        // Сразу после запуска страж не знает, что разрешали прошлому, и тревогу не поднимает.
        _time.Advance(AccessGate.PermitHolds.TotalSeconds + 1);
        _server.Forged += () => _forged++;
        _server.Listen();
        _serving = _server.RunAsync(_stop.Token);
    }

    private RemoteGuard Remote(BlockingCollection<DenialAttempt>? denied = null, BlockingCollection<SelfEventKind>? happened = null)
    {
        var remote = new RemoteGuard(_name, requireSystemServer: false);
        remote.Denied += a => denied?.Add(a);
        remote.Happened += k => happened?.Add(k);
        remote.Start();
        _remotes.Add(remote);
        return remote;
    }

    private static GuardRequest Request(string id) => new(id, @"C:\u\" + id, @"C:\u\a.exe", "S-1");

    [Fact]
    public void Answer_comes_after_the_new_state()
    {
        var remote = Remote();
        for (var i = 0; i < 30; i++)
        {
            Assert.True(remote.Add(Request("p" + i)).Success);
            Assert.Equal(i + 1, remote.Programs.Count);
        }

        Assert.Equal(@"C:\real\p3\x.ini", remote.Vaults.RealPath(@"C:\u\p3\x.ini"));
    }

    private void Allow(PinAction action) => Assert.Equal(PinOutcome.Ok, _access.Allow(action, Good).Outcome);

    [Fact]
    public void Decoys_go_up_freely_and_come_down_only_with_the_pin()
    {
        using var seen = new BlockingCollection<DecoyInfo>();
        var remote = Remote();
        remote.DecoysChanged += seen.Add;
        Assert.True(remote.SetDecoys(true).Success);
        while (seen.TryTake(out var info, 5000) && !info.On)
        {
        }

        Assert.Equal("exodus", Assert.Single(remote.Decoys.Spots).Id);
        Assert.False(remote.SetDecoys(false).Success);
        Assert.True(_fake.Decoys.On);
        Assert.Equal(1, _forged);
        // PIN вводили на другое.
        Allow(PinAction.Pause);
        Assert.False(remote.SetDecoys(false).Success);
        Allow(PinAction.Decoys);
        Assert.True(remote.SetDecoys(false).Success);
        Assert.Empty(remote.Decoys.Spots);
    }

    [Fact]
    public void Service_can_do_only_what_the_pin_was_for_and_an_attempt_at_more_is_an_alarm()
    {
        using var happened = new BlockingCollection<SelfEventKind>();
        var remote = Remote(happened: happened);
        foreach (var id in new[] { "a", "b", "c" })
            remote.Add(Request(id));
        Assert.False(remote.Remove("a").Success);
        Assert.Equal(1, _forged);
        while (happened.TryTake(out var kind, 5000) && kind != SelfEventKind.Forged)
        {
        }

        Allow(PinAction.Skip("a", "b"));
        Assert.True(remote.IsAllowed(PinAction.Skip("a", "b")));
        Assert.False(remote.IsAllowed(PinAction.Skip("a", "c")));
        Assert.False(remote.Remove("c").Success);
        Assert.False(remote.SetPaused(true));
        Assert.False(_fake.Paused);
        Assert.True(remote.RemoveAll(["a", "b"]).Success);
        Assert.Equal(GuardProblem.StalePin, remote.Remove("b").Error);
        Assert.Equal("c", Assert.Single(remote.Programs).Id);
        // «c» и пауза: на них PIN не вводили. Вопрос и уже потраченное согласие это не взлом.
        Assert.Equal(3, _forged);

        Allow(PinAction.Skip("c"));
        _time.Advance(AccessGate.PermitHolds.TotalSeconds + 1);
        Assert.Equal(GuardProblem.StalePin, remote.Remove("c").Error);
        Assert.Equal(3, _forged);

        Allow(PinAction.Pause);
        remote.SetPaused(true);
        Assert.True(_fake.Paused);
        // Включить обратно можно всегда, а выключить снова уже нет.
        remote.SetPaused(false);
        Assert.False(_fake.Paused);
        remote.SetPaused(true);
        Assert.False(_fake.Paused);
    }

    [Fact]
    public void Old_data_is_cleared_only_with_its_own_pin()
    {
        var remote = Remote();
        Assert.False(remote.Clear("discord").Success);
        Allow(PinAction.Skip("discord"));
        Assert.False(remote.Clear("discord").Success);
        Assert.Null(_fake.Cleared);
        Allow(PinAction.Clear("discord"));
        Assert.False(remote.Clear("telegram").Success);
        Assert.True(remote.Clear("discord").Success);
        Assert.Equal("discord", _fake.Cleared);
        // Одного PIN хватает на один раз.
        Assert.False(remote.Clear("discord").Success);
    }

    [Fact]
    public void Trust_covers_only_the_shown_plugins()
    {
        Allow(PinAction.Trust("obs", ["A1", "B2"]));
        Assert.False(_access.IsAllowed(PinAction.Trust("obs", ["C3"])));
        Assert.False(_access.IsAllowed(PinAction.Trust("telegram", ["A1"])));
        Assert.False(_access.IsAllowed(new(PinActionKind.Trust, [], [])));
        Assert.Equal(Consent.Given, _access.Spend(PinAction.Trust("obs", ["A1"])));
        Assert.Equal(Consent.Stale, _access.Spend(PinAction.Trust("obs", ["B2"])));
    }

    [Fact]
    public void Lost_guard_is_reported_at_once_and_the_killer_goes_to_the_next_one()
    {
        var remote = Remote();
        using var lost = new BlockingCollection<ProcessKey>();
        remote.Lost += (pid, since) => lost.Add(new(pid, since));
        var killer = new ProcessKey(77, DateTimeOffset.Now);
        Assert.True(remote.Accuse(killer).Success);
        Assert.Equal(killer, _fake.Accused);
        _stop.Cancel();
        Assert.True(lost.TryTake(out var gone, 5000));
        Assert.Equal(new(Environment.ProcessId, ProcessClock.Of(Environment.ProcessId)!.Value), gone);
        Assert.Equal(GuardProblem.NoGuard, remote.Accuse(killer).Error);
    }

    [Fact]
    public void Guard_learns_the_windows_of_the_service_and_forgets_them_with_it()
    {
        var remote = Remote();
        var me = new ProcessKey(Environment.ProcessId, ProcessClock.Of(Environment.ProcessId)!.Value);
        remote.SetWindows([me]);
        Assert.True(SpinWait.SpinUntil(() => _server.OwnsWindow(me.Pid), 5000));
        Assert.False(_server.OwnsWindow(4));
        // Тот же номер, но процесс другой.
        remote.SetWindows([me with { StartTime = me.StartTime.AddSeconds(-1) }]);
        Assert.True(SpinWait.SpinUntil(() => !_server.OwnsWindow(me.Pid), 5000));
        remote.SetWindows([me]);
        Assert.True(SpinWait.SpinUntil(() => _server.OwnsWindow(me.Pid), 5000));
        remote.Dispose();
        Assert.True(SpinWait.SpinUntil(() => !_server.OwnsWindow(me.Pid), 5000));
    }

    [Fact]
    public async Task Long_move_does_not_hold_the_pause_and_the_answers()
    {
        var remote = Remote();
        _fake.Slow.Reset();
        var adding = Task.Run(() => remote.Add(Request("big")));
        await Task.Delay(200);
        Allow(PinAction.Pause);
        Assert.True(await Task.Run(() => remote.SetPaused(true)).WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(await Task.Run(() => remote.Accuse(new(7, DateTimeOffset.Now)).Success).WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(adding.IsCompleted);
        _fake.Slow.Set();
        Assert.True((await adding).Success);
    }

    [Fact]
    public async Task Taken_name_does_not_cut_the_service_off()
    {
        var name = _name + "busy";
        using var squatter = new NamedPipeServerStream(name, PipeDirection.InOut, 1);
        var server = new GuardServer(_fake, _access, new Verdict(true), name, time: _time);
        var serving = server.RunAsync(_stop.Token);
        Assert.True(SpinWait.SpinUntil(() => PipeAddress.Find(name) != name, 5000));
        var remote = new RemoteGuard(name, requireSystemServer: false);
        _remotes.Add(remote);
        remote.Start();
        Assert.True(remote.IsConnected);
        Assert.True((await Task.Run(() => remote.Add(Request("a")))).Success);
    }

    [Fact]
    public void Pause_ends_by_itself()
    {
        var remote = Remote();
        using var lost = new BlockingCollection<int>();
        remote.PauseLost += () => lost.Add(1);
        void Pause()
        {
            Allow(PinAction.Pause);
            Assert.True(remote.SetPaused(true));
        }

        Pause();
        _time.Advance(3600);
        _server.CheckPause();
        Assert.True(_fake.Paused);
        _time.Advance(GuardServer.LongestPause.TotalSeconds);
        _server.CheckPause();
        Assert.False(_fake.Paused);
        // Служба узнаёт и возвращает окно.
        Assert.True(lost.TryTake(out _, 5000));
        remote.SetPaused(false);
        Assert.False(lost.TryTake(out _, 200));

        Pause();
        _server.EndPause("вход");
        Assert.False(_fake.Paused);
        Assert.True(lost.TryTake(out _, 5000));

        // Службы больше нет, вернуть охрану некому.
        Pause();
        remote.Dispose();
        Thread.Sleep(300);
        _server.CheckPause();
        Assert.True(_fake.Paused);
        _time.Advance(GuardServer.PauseAlone.TotalSeconds + 1);
        _server.CheckPause();
        Assert.False(_fake.Paused);
    }

    [Fact]
    public void Service_without_the_guard_does_not_say_that_there_is_no_pin()
    {
        var remote = new RemoteGuard(_name, requireSystemServer: false);
        Assert.True(remote.State.HasPin);
        using var known = new BlockingCollection<AccessState>();
        remote.StateChanged += known.Add;
        remote.Start();
        _remotes.Add(remote);
        Assert.True(known.TryTake(out var state, 5000));
        Assert.Equal(new(true, true), state);
    }

    private (Inquest Inquest, SelfJournal Self, List<string> Log) Investigate(RemoteGuard remote, Killing? found, TimeSpan? limit = null, Func<string, bool>? isUpdate = null)
    {
        var log = new List<string>();
        var self = new SelfJournal(new JournalFile<SelfEvent>(_folder.File(Guid.NewGuid().ToString("N"))));
        return (new((_, _) => found, remote, self, [], log.Add, _stop.Token, limit, isUpdate), self, log);
    }

    private static IReadOnlyList<SelfEvent> Events(SelfJournal self)
    {
        IReadOnlyList<SelfEvent> all = [];
        self.Visit(events => all = [.. events]);
        return all;
    }

    [Fact]
    public void Broken_link_accuses_nobody_and_one_kill_is_told_once()
    {
        var remote = Remote();
        var (quiet, none, _) = Investigate(remote, null);
        quiet.GuardLost(1, DateTime.UtcNow);
        Assert.Empty(Events(none));

        var signed = new Killing(new("Taskmgr.exe", null, "User"), []);
        var (inquest, self, _) = Investigate(remote, signed);
        inquest.GuardLost(500, DateTime.UtcNow);
        inquest.GuardLost(600, DateTime.UtcNow);
        inquest.GuardBroken(SelfEventKind.Killed, 500, DateTime.UtcNow);
        inquest.GuardBroken(SelfEventKind.Killed, 600, DateTime.UtcNow);
        Assert.Equal(2, Events(self).Sum(e => e.Count));
        inquest.GuardBroken(SelfEventKind.Killed, 700, DateTime.UtcNow);
        Assert.Equal(3, Events(self).Sum(e => e.Count));
    }

    [Fact]
    public void Windows_finishing_a_crashed_guard_is_not_a_killer()
    {
        var (inquest, self, _) = Investigate(Remote(), new(new(Path.Combine(Environment.SystemDirectory, "WerFault.exe"), null, "SYSTEM"), []));
        inquest.GuardLost(500, DateTime.UtcNow);
        var e = Assert.Single(Events(self));
        Assert.Equal((SelfEventKind.Crashed, null), (e.Kind, e.By));
    }

    [Fact]
    public void Installer_with_a_permit_may_kill_a_hung_guard()
    {
        using var setup = new KillerTests();
        var process = setup.Unsigned();
        Thread.Sleep(300);
        var killing = new Killing(new("setup.exe", null, "User"), [KillerTests.Now(process)]);
        var (inquest, self, log) = Investigate(Remote(), killing, isUpdate: path => path == "setup.exe");
        inquest.GuardLost(1, DateTime.UtcNow);
        Assert.Empty(Events(self));
        Assert.DoesNotContain(log, l => l.StartsWith("приостановил", StringComparison.Ordinal));
        Assert.False(KillerTests.IsFrozen(process));

        (inquest, self, log) = Investigate(Remote(), killing, isUpdate: _ => false);
        inquest.GuardLost(1, DateTime.UtcNow);
        Assert.Single(Events(self));
        Assert.Contains(log, l => l.StartsWith("приостановил", StringComparison.Ordinal));
    }

    [Fact]
    public void Held_killer_goes_free_if_the_guard_refuses_or_never_returns()
    {
        using var killer = new KillerTests();
        var process = killer.Unsigned();
        Thread.Sleep(300);
        var killing = new Killing(new("virus.exe", null, "User"), [KillerTests.Now(process)]);
        _fake.Refuse = true;
        var (refused, _, first) = Investigate(Remote(), killing);
        refused.GuardLost(1, DateTime.UtcNow);
        Assert.Contains(first, l => l.StartsWith("приостановил", StringComparison.Ordinal));
        Assert.Equal(process.Id, _fake.Accused!.Value.Pid);
        Assert.False(KillerTests.IsFrozen(process));

        var alone = new RemoteGuard(_name + "none", requireSystemServer: false);
        var (lonely, _, second) = Investigate(alone, killing, TimeSpan.FromMilliseconds(500));
        lonely.GuardLost(2, DateTime.UtcNow);
        Assert.Contains(second, l => l.StartsWith("страж не вернулся", StringComparison.Ordinal));
        Assert.False(KillerTests.IsFrozen(process));
    }

    [Fact]
    public void News_wait_for_the_service_and_the_frozen_are_repeated()
    {
        _fake.Deny(Samples.Attempt(Samples.Process(1), frozen: false));
        _fake.Deny(Samples.Attempt(Samples.Process(2)));
        _server.Note(SelfEventKind.WrongKey);
        using var denied = new BlockingCollection<DenialAttempt>();
        using var happened = new BlockingCollection<SelfEventKind>();
        var first = Remote(denied, happened);
        Assert.Equal([1, 2], new[] { Take(denied).Process.Pid, Take(denied).Process.Pid });
        Assert.True(happened.TryTake(out var kind, 5000));
        Assert.Equal(SelfEventKind.WrongKey, kind);
        first.Dispose();

        using var again = new BlockingCollection<DenialAttempt>();
        var second = Remote(again);
        var repeated = Take(again);
        Assert.Equal((2, true), (repeated.Process.Pid, repeated.Frozen));
        Assert.False(again.TryTake(out _, 200));
        second.Dispose();

        _fake.Exit(Samples.Process(2).Key);
        using var gone = new BlockingCollection<DenialAttempt>();
        Remote(gone);
        Assert.False(gone.TryTake(out _, 300));
    }

    [Fact]
    public async Task Stranger_learns_nothing()
    {
        var name = _name + "x";
        var closed = new GuardServer(_fake, _access, new Verdict(false), name).RunAsync(_stop.Token);
        await Assert.ThrowsAnyAsync<Exception>(() => PipeClient.ConnectAsync(name, false, TimeSpan.FromSeconds(5), _stop.Token));
        _stop.Cancel();
        await closed;
    }

    private static DenialAttempt Take(BlockingCollection<DenialAttempt> from) => from.TryTake(out var a, 5000) ? a : throw new TimeoutException();

    public void Dispose()
    {
        foreach (var remote in _remotes)
            remote.Dispose();
        _stop.Cancel();
        _serving.Wait(5000);
        _access.Dispose();
        _folder.Dispose();
    }
}
