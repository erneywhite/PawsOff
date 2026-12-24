using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using PawsOff.Core;
using PawsOff.Ipc;

namespace PawsOff.Tests;

public class ProtocolTests
{
    private static MemoryStream Frame(string json, uint? length = null)
    {
        var payload = Encoding.UTF8.GetBytes(json);
        var frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, length ?? (uint)payload.Length);
        payload.CopyTo(frame, 4);
        return new MemoryStream(frame);
    }

    private static async Task<ErrorCode> Fails(Stream stream) =>
        (await Assert.ThrowsAsync<IpcProtocolException>(
            () => Protocol.ReadAsync(stream, Protocol.MaxRequestBytes))).Code;

    [Fact]
    public async Task Message_survives_round_trip()
    {
        var sent = new Decide(7, Guid.NewGuid(), UserDecision.Quarantine);
        var stream = new MemoryStream(Protocol.Encode(sent, Protocol.MaxRequestBytes));

        Assert.Equal(sent, await Protocol.ReadAsync(stream, Protocol.MaxRequestBytes));
        Assert.Null(await Protocol.ReadAsync(stream, Protocol.MaxRequestBytes));
    }

    [Fact]
    public void Event_round_trips_with_lists()
    {
        var entry = Samples.Event();
        var frame = Protocol.Encode(new EventChanged(entry), Protocol.MaxResponseBytes);
        var back = Assert.IsType<EventChanged>(Protocol.Decode(frame.AsMemory(4))).Event;

        Assert.Equal(entry.Id, back.Id);
        Assert.Equal(entry.Files, back.Files);
        Assert.Equal(entry.Process, back.Process);
    }

    [Theory]
    [InlineData(Protocol.MaxRequestBytes + 1u)]
    [InlineData(uint.MaxValue)]
    [InlineData(0u)]
    public async Task Bad_length_is_rejected_before_reading_the_body(uint length) =>
        Assert.Equal(ErrorCode.BadMessage, await Fails(Frame("{}", length)));

    [Theory]
    [InlineData("не json")]
    [InlineData("[1]")]
    [InlineData("{}")]
    [InlineData("""{"v":1}""")]
    [InlineData("""{"v":1,"message":null}""")]
    [InlineData("""{"v":1,"message":{}}""")]
    [InlineData("""{"v":1,"message":{"type":"grantAccess"}}""")]
    [InlineData("""{"v":1,"message":{"type":"hello","extra":1}}""")]
    [InlineData("""{"v":1,"message":{"type":"decide","requestId":1}}""")]
    [InlineData("""{"v":1,"message":{"type":"decide","requestId":1,"eventId":"00000000-0000-0000-0000-000000000001","decision":1}}""")]
    public async Task Broken_message_is_rejected(string json) =>
        Assert.Equal(ErrorCode.BadMessage, await Fails(Frame(json)));

    [Fact]
    public async Task Other_version_is_reported_as_such() =>
        Assert.Equal(ErrorCode.VersionMismatch,
            await Fails(Frame("""{"v":2,"message":{"type":"somethingNew","x":1}}""")));

    [Fact]
    public async Task Truncated_body_is_rejected() =>
        Assert.Equal(ErrorCode.BadMessage, await Fails(Frame("{}", 100)));

    [Fact]
    public void Oversized_message_is_not_sent() =>
        Assert.Throws<IpcProtocolException>(() => Protocol.Encode(new Error(ErrorCode.BadMessage, new string('x', 200)), 100));
}

public sealed class PipeTests : IDisposable
{
    private sealed class Verdict(bool allow) : IClientVerifier
    {
        public bool Verify(NamedPipeServerStream pipe) => allow;
    }

    private readonly TempFolder _folder = new();
    private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(30));
    private readonly string _name = "PawsOff.test." + Guid.NewGuid().ToString("N");
    private readonly DemoGuard _guard = new();
    private readonly GuardHost _host;
    private Task _server = Task.CompletedTask;

    public PipeTests()
    {
        _host = new GuardHost(_guard, new Journal(_folder.File("j.jsonl")), flushEvery: TimeSpan.FromHours(1),
            access: new AccessGate(_folder.File("access.json"), iterations: 1000));
        _host.Start();
    }

    private void Serve(IClientVerifier verifier) =>
        _server = new PipeServer(_host, verifier, _name).RunAsync(_stop.Token);

    private Task<PipeClient> Connect(bool requireSystem = false) =>
        PipeClient.ConnectAsync(_name, requireSystem, TimeSpan.FromSeconds(10), _stop.Token);

    [Fact]
    public async Task Snapshot_decision_and_push()
    {
        Serve(new Verdict(true));
        await using var client = await Connect();
        _guard.Emit();
        var pushed = Assert.IsType<EventChanged>(await client.ReadAsync(_stop.Token)).Event;

        await client.SendAsync(new GetSnapshot(), _stop.Token);
        Assert.Equal(3, Assert.IsType<Snapshot>(await client.ReadAsync(_stop.Token)).Programs.Count);
        Assert.Equal(pushed.Id, Assert.IsType<EventChanged>(await client.ReadAsync(_stop.Token)).Event.Id);
        Assert.IsType<SnapshotEnd>(await client.ReadAsync(_stop.Token));

        await client.SendAsync(new Decide(1, pushed.Id, UserDecision.Quarantine), _stop.Token);
        var changed = Assert.IsType<EventChanged>(await client.ReadAsync(_stop.Token)).Event;
        Assert.Equal(UserDecision.Quarantine, changed.Decision);
        Assert.True(Assert.IsType<DecisionResult>(await client.ReadAsync(_stop.Token)).Success);
    }

    [Fact]
    public async Task Guard_is_paused_only_with_the_right_pin()
    {
        var paused = new List<bool>();
        _host.PausedChanged += paused.Add;
        Serve(new Verdict(true));
        await using var client = await Connect();
        async Task<PinAnswer> Ask(IpcMessage message)
        {
            await client.SendAsync(message, _stop.Token);
            return Assert.IsType<PinAnswer>(await client.ReadAsync(_stop.Token));
        }

        Assert.Equal(PinOutcome.NotSet, (await Ask(new PauseGuard(1, ""))).Result.Outcome);
        var created = await Ask(new SetPin(2, null, "4071"));
        Assert.Equal(new AccessState(false, false), created.Access);
        Assert.Equal(new AccessState(true, true), (await Ask(new ConfirmRecoveryKey(5, created.Result.RecoveryKey!))).Access);
        Assert.Equal(PinOutcome.Wrong, (await Ask(new PauseGuard(3, "1704"))).Result.Outcome);
        Assert.Empty(paused);
        Assert.Equal(PinOutcome.Ok, (await Ask(new PauseGuard(4, "4071"))).Result.Outcome);
        Assert.Equal([true], paused);
    }

    [Fact]
    public async Task Unverified_client_gets_nothing()
    {
        Serve(new Verdict(false));

        var error = await Assert.ThrowsAsync<IpcProtocolException>(() => Connect());
        Assert.Equal(ErrorCode.NotAllowed, error.Code);
    }

    [Fact]
    public async Task Server_message_from_client_closes_the_connection()
    {
        Serve(new Verdict(true));
        await using var client = await Connect();
        await client.SendAsync(new Welcome(), _stop.Token);

        Assert.IsType<Error>(await client.ReadAsync(_stop.Token));
        Assert.Null(await client.ReadAsync(_stop.Token));
    }

    [Fact]
    public async Task Server_that_is_not_system_is_refused()
    {
        Serve(new Verdict(true));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Connect(requireSystem: true));
    }

    [Fact]
    public void System_owner_check()
    {
        Assert.True(PipeClient.IsSystemOwner(new SecurityIdentifier("S-1-5-18")));
        Assert.False(PipeClient.IsSystemOwner(new SecurityIdentifier("S-1-5-32-544")));
        Assert.False(PipeClient.IsSystemOwner(null));
    }

    [Fact]
    public async Task Path_verifier_compares_the_client_exe()
    {
        using var current = Process.GetCurrentProcess();
        Serve(new ExePathClientVerifier(current.MainModule!.FileName));
        await using var client = await Connect();

        Assert.False(new ExePathClientVerifier(@"C:\other\PawsOff.App.exe").Matches(current.MainModule!.FileName));
    }

    public void Dispose()
    {
        _stop.Cancel();
        _server.GetAwaiter().GetResult();
        _host.Dispose();
        _stop.Dispose();
        _folder.Dispose();
    }
}
