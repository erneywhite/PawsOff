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

        public GuardActionResult Add(GuardRequest r)
        {
            List.Add(new(r.Id, r.Name, r.Kind, ProtectionStatus.Protected, r.DataPath, r.Publisher, null));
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
    private readonly FakeGuard _fake = new();
    private readonly AccessGate _access;
    private readonly GuardServer _server;
    private readonly List<RemoteGuard> _remotes = [];
    private Task _serving = Task.CompletedTask;

    public GuardLinkTests()
    {
        _access = new(_folder.File("access.json"), iterations: 1000);
        _access.ConfirmRecoveryKey(_access.SetPin(null, Good).RecoveryKey!);
        _server = new(_fake, _access, new Verdict(true), _name, time: _time);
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

    private static GuardRequest Request(string id) => new(id, "Telegram", ProgramKind.Telegram, @"C:\u\" + id, @"C:\u\a.exe", "Telegram FZ-LLC", "S-1");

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

    [Fact]
    public void Nothing_opens_without_the_right_pin()
    {
        var remote = Remote();
        remote.Add(Request("a"));
        remote.Add(Request("b"));
        Assert.False(remote.Remove("a").Success);
        remote.SetPaused(true);
        Assert.False(_fake.Paused);
        Assert.Equal(PinOutcome.Wrong, remote.Check("0000").Outcome);
        Assert.False(remote.Remove("a").Success);

        Assert.Equal(PinOutcome.Ok, remote.Check(Good).Outcome);
        Assert.True(remote.Remove("a").Success);
        Assert.Equal("b", Assert.Single(remote.Programs).Id);
        _time.Advance(GuardServer.PinHolds.TotalSeconds + 1);
        Assert.False(remote.Remove("b").Success);
        // Включить обратно можно всегда.
        _fake.Paused = false;
        remote.SetPaused(false);
        Assert.False(_fake.Paused);
    }

    [Fact]
    public void Second_connection_does_not_inherit_the_pin()
    {
        var first = Remote();
        first.Add(Request("a"));
        Assert.Equal(PinOutcome.Ok, first.Check(Good).Outcome);
        first.Dispose();
        Assert.False(Remote().Remove("a").Success);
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
