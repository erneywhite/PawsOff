using System.Collections.Concurrent;
using System.IO.Pipes;
using PawsOff.Core;
using PawsOff.Ipc;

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
        public GuardActionResult Accuse(ProcessKey process)
        {
            Accused = process;
            return GuardActionResult.Ok;
        }

        public GuardActionResult Add(GuardRequest r)
        {
            List.Add(new(r.Id, r.Id, ProgramKind.Telegram, ProtectionStatus.Protected, r.DataPath, null, null));
            ProgramChanged?.Invoke(List[^1]);
            return GuardActionResult.Ok;
        }

        public GuardActionResult Remove(string id) => new(List.RemoveAll(p => p.Id == id) > 0);
        public void SetPaused(bool paused) => Paused = paused;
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
        _server = new(_fake, _access, new Verdict(true), _name);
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
        remote.SetPaused(true);
        Assert.False(_fake.Paused);
        Assert.True(remote.Remove("a").Success);
        Assert.True(remote.Remove("b").Success);
        Assert.False(remote.Remove("b").Success);
        Assert.Equal("c", Assert.Single(remote.Programs).Id);
        Assert.Equal(5, _forged);

        Allow(PinAction.Skip("c"));
        _time.Advance(AccessGate.PermitHolds.TotalSeconds + 1);
        Assert.False(remote.Remove("c").Success);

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
    public void Trust_covers_only_the_shown_plugins()
    {
        Allow(PinAction.Trust("obs", ["A1", "B2"]));
        Assert.False(_access.IsAllowed(PinAction.Trust("obs", ["C3"])));
        Assert.False(_access.IsAllowed(PinAction.Trust("telegram", ["A1"])));
        Assert.False(_access.IsAllowed(new(PinActionKind.Trust, [], [])));
        Assert.True(_access.Spend(PinAction.Trust("obs", ["A1"])));
        Assert.False(_access.Spend(PinAction.Trust("obs", ["B2"])));
    }

    [Fact]
    public void Lost_guard_is_reported_at_once_and_the_killer_goes_to_the_next_one()
    {
        var remote = Remote();
        using var lost = new BlockingCollection<int>();
        remote.Lost += lost.Add;
        var killer = new ProcessKey(77, DateTimeOffset.Now);
        Assert.True(remote.Accuse(killer).Success);
        Assert.Equal(killer, _fake.Accused);
        _stop.Cancel();
        Assert.True(lost.TryTake(out var pid, 5000));
        Assert.Equal(Environment.ProcessId, pid);
        Assert.Equal(GuardProblem.NoGuard, remote.Accuse(killer).Error);
    }

    [Fact]
    public void Guard_learns_the_windows_of_the_service_and_forgets_them_with_it()
    {
        var remote = Remote();
        remote.SetWindows([42]);
        Assert.True(_server.OwnsWindow(42));
        Assert.False(_server.OwnsWindow(43));
        remote.Dispose();
        Assert.True(SpinWait.SpinUntil(() => !_server.OwnsWindow(42), 5000));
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
