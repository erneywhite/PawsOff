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
    private readonly AccessGate _access;
    private Task _server = Task.CompletedTask;

    public PipeTests()
    {
        _host = new GuardHost(_guard, new Journal(_folder.File("j.jsonl")), flushEvery: TimeSpan.FromHours(1),
            access: _access = new AccessGate(_folder.File("access.json"), iterations: 1000));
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
        Assert.True(Assert.IsType<DecoysNow>(await client.ReadAsync(_stop.Token)).Decoys.On);
        Assert.Equal(pushed.Id, Assert.IsType<EventChanged>(await client.ReadAsync(_stop.Token)).Event.Id);
        Assert.IsType<SnapshotEnd>(await client.ReadAsync(_stop.Token));

        await client.SendAsync(new Decide(1, pushed.Id, UserDecision.Quarantine), _stop.Token);
        var changed = Assert.IsType<EventChanged>(await client.ReadAsync(_stop.Token)).Event;
        Assert.Equal(UserDecision.Quarantine, changed.Decision);
        Assert.True(Assert.IsType<DecisionResult>(await client.ReadAsync(_stop.Token)).Success);
    }

    [Fact]
    public async Task Pin_goes_past_the_service_and_allows_one_action_once()
    {
        var paused = new List<bool>();
        _host.PausedChanged += paused.Add;
        Serve(new Verdict(true));
        var pinName = PinServer.NameFor(_name);
        var pins = new PinServer(_access, new Verdict(true), pinName);
        var serving = pins.RunAsync(_stop.Token);
        await using var service = await Connect();
        await using var guard = await PipeClient.ConnectAsync(pinName, false, TimeSpan.FromSeconds(10), _stop.Token);
        Assert.Equal(_access.Mark, Assert.IsType<MarkNow>(await guard.ReadAsync(_stop.Token)).Mark);
        Assert.False(Assert.IsType<HelloNow>(await guard.ReadAsync(_stop.Token)).On);
        async Task<PinAnswer> Ask(IpcMessage message)
        {
            await guard.SendAsync(message, _stop.Token);
            return Assert.IsType<PinAnswer>(await guard.ReadAsync(_stop.Token));
        }

        async Task<bool> Pause()
        {
            await service.SendAsync(new PauseGuard(1), _stop.Token);
            return Assert.IsType<DecisionResult>(await service.ReadAsync(_stop.Token)).Success;
        }

        Assert.Equal(PinOutcome.NotSet, (await Ask(new Allow(1, PinAction.Pause, ""))).Result.Outcome);
        var created = await Ask(new SetPin(2, null, "4071"));
        Assert.Equal(new AccessState(false, false), created.Access);
        Assert.Equal(new AccessState(true, true), (await Ask(new ConfirmRecoveryKey(5, created.Result.RecoveryKey!))).Access);
        Assert.Equal(PinOutcome.Wrong, (await Ask(new Allow(3, PinAction.Pause, "1704"))).Result.Outcome);
        Assert.False(await Pause());
        Assert.Equal(PinOutcome.Ok, (await Ask(new Allow(3, PinAction.Skip("telegram"), "4071"))).Result.Outcome);
        Assert.False(await Pause());
        Assert.Empty(paused);
        Assert.Equal(PinOutcome.Ok, (await Ask(new Allow(4, PinAction.Pause, "4071"))).Result.Outcome);
        Assert.True(await Pause());
        Assert.False(await Pause());
        Assert.Equal([true], paused);

        pins.Alarm();
        Assert.IsType<GuardAlarm>(await guard.ReadAsync(_stop.Token));
        // PIN в канале службы это нарушение: соединение закрыто.
        await service.SendAsync(new SetPin(6, null, "4071"), _stop.Token);
        Assert.IsType<Error>(await service.ReadAsync(_stop.Token));
        _stop.Cancel();
        await serving;
    }

    [Fact]
    public void Installer_needs_administrator_rights()
    {
        Assert.Equal(Environment.IsPrivilegedProcess, ExePathClientVerifier.IsElevated(Environment.ProcessId));
        Assert.False(ExePathClientVerifier.IsElevated(-1));
    }

    /// <summary>Новый установщик говорит со стражем прошлой версии: после первого выпуска эти строки менять нельзя.</summary>
    [Fact]
    public void Update_messages_stay_the_same()
    {
        string Text(IpcMessage m) => System.Text.Encoding.UTF8.GetString(Protocol.Encode(m, Protocol.MaxRequestBytes).AsSpan(4));
        Assert.Equal("""{"v":1,"message":{"type":"askUpdate","requestId":1}}""", Text(new AskUpdate(1)));
        Assert.Equal("""{"v":1,"message":{"type":"prepareUpdate","requestId":2,"pin":"1704"}}""", Text(new PrepareUpdate(2, "1704")));
        Assert.Equal("""{"v":1,"message":{"type":"finishUpdate","requestId":3}}""", Text(new FinishUpdate(3)));
        Assert.Equal("PawsOff.pin.v1", PinServer.PipeName);
    }

    [Fact]
    public async Task Guard_is_lifted_for_good_only_after_the_pin_and_only_once()
    {
        _access.ConfirmRecoveryKey(_access.SetPin(null, "4071").RecoveryKey!);
        var name = _name + ".r";
        var lifted = 0;
        var kept = new RecoveryProblem(RecoveryTrouble.Kept, @"C:\u\Telegram", @"C:\real\tg");
        var pins = new PinServer(_access, new Verdict(false), name, setup: new Verdict(true), open: () => [new("tg", "Telegram", ProgramKind.Telegram, [5])])
        {
            Lift = () =>
            {
                lifted++;
                return [kept];
            },
        };
        var serving = pins.RunAsync(_stop.Token);
        using (var link = await PawsOff.Setup.GuardLink.ConnectAsync(null, TimeSpan.FromSeconds(10), pipeName: name))
        {
            var info = await link!.AskRemovalAsync();
            Assert.True(info!.NeedsPin);
            Assert.Null(info.SafePlace);
            Assert.Single(info.Open);
            Assert.Null(await link.LiftAsync());
            Assert.Equal(PinOutcome.Wrong, (await link.AllowRemovalAsync("1704")).Outcome);
            Assert.Null(await link.LiftAsync());
            // PIN на обновление охрану не снимает.
            Assert.Equal(PinOutcome.Ok, (await link.PrepareAsync("4071")).Outcome);
            Assert.Null(await link.LiftAsync());
            Assert.Equal(PinOutcome.Ok, (await link.AllowRemovalAsync("4071")).Outcome);
            Assert.Equal(0, lifted);
            Assert.Equal([kept], await link.LiftAsync());
            Assert.Null(await link.LiftAsync());
            Assert.Equal(1, lifted);
        }

        _stop.Cancel();
        await serving;
    }

    [Fact]
    public async Task Installer_may_only_replace_the_files_and_only_while_it_is_there()
    {
        _access.SetPin(null, "4071");
        var name = _name + ".s";
        var pins = new PinServer(_access, new Verdict(false), name, setup: new Verdict(true), open: () => [new("tg", "Telegram", ProgramKind.Telegram, [5])]);
        var updating = new System.Collections.Concurrent.BlockingCollection<bool>();
        pins.Updating += updating.Add;
        var serving = pins.RunAsync(_stop.Token);
        Task<PawsOff.Setup.GuardLink?> Link() => PawsOff.Setup.GuardLink.ConnectAsync(null, TimeSpan.FromSeconds(10), pipeName: name);

        // Настройка не пройдена, снимать нечего.
        using (var early = await Link())
        {
            Assert.False((await early!.AskAsync())!.NeedsPin);
            Assert.Equal(PinOutcome.Ok, (await early.PrepareAsync("")).Outcome);
            Assert.True(updating.Take(_stop.Token));
            Assert.True(await early.FinishAsync());
            Assert.False(updating.Take(_stop.Token));
        }

        var key = _access.SetPin(null, "4071").RecoveryKey!;
        _access.ConfirmRecoveryKey(key);
        using (var link = await Link())
        {
            var info = await link!.AskAsync();
            Assert.True(info!.NeedsPin);
            Assert.Equal("Telegram", Assert.Single(info.Open).Name);
            Assert.Equal(_access.Mark, link.Mark);
            Assert.Equal(PinOutcome.Wrong, (await link.PrepareAsync("1704")).Outcome);
            Assert.Empty(updating);
            Assert.Equal(PinOutcome.Ok, (await link.PrepareAsync("4071")).Outcome);
            Assert.True(updating.Take(_stop.Token));
        }

        // Пропал, не закончив.
        Assert.False(updating.Take(_stop.Token));
        Assert.False(pins.IsUpdating);

        // Других просьб от него не принимаем, даже с верным PIN.
        await using (var client = await PipeClient.ConnectAsync(name, false, TimeSpan.FromSeconds(10), _stop.Token))
        {
            Assert.IsType<MarkNow>(await client.ReadAsync(_stop.Token));
            await client.SendAsync(new Allow(1, PinAction.Pause, "4071"), _stop.Token);
            Assert.Null(await client.ReadAsync(_stop.Token));
        }

        // Нового стража запустили посреди обновления: PIN уже введён в прежнего.
        pins.IsUpdating = true;
        using (var link = await Link())
            Assert.True(await link!.FinishAsync());
        Assert.False(updating.Take(_stop.Token));
        Assert.Empty(updating);
        _stop.Cancel();
        await serving;
    }

    [Fact]
    public async Task Alarm_waits_for_the_window_and_a_stranger_cannot_try_pins()
    {
        var pins = new PinServer(_access, new Verdict(true), _name + ".a");
        pins.Alarm();
        var serving = pins.RunAsync(_stop.Token);
        await using (var window = await PipeClient.ConnectAsync(_name + ".a", false, TimeSpan.FromSeconds(10), _stop.Token))
            Assert.IsType<GuardAlarm>(await window.ReadAsync(_stop.Token));
        var closed = new PinServer(_access, new Verdict(false), _name + ".b").RunAsync(_stop.Token);
        await Assert.ThrowsAnyAsync<Exception>(() => PipeClient.ConnectAsync(_name + ".b", false, TimeSpan.FromSeconds(5), _stop.Token));
        _stop.Cancel();
        await Task.WhenAll(serving, closed);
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
