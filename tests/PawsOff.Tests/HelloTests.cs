using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using PawsOff.App.Backend;
using PawsOff.Core;
using PawsOff.Ipc;

namespace PawsOff.Tests;

public sealed class HelloTests : IDisposable
{
    private const string Pin = "4071";
    private static readonly string Me = WindowsIdentity.GetCurrent().User!.Value;

    /// <summary>Windows Hello, которого можно сбросить и заставить молчать.</summary>
    private sealed class FakeHello : IHello
    {
        public RSA? Key { get; set; }
        public int Asked { get; private set; }
        public bool Refuses { get; set; }
        public bool Waits { get; set; }
        public TaskCompletionSource? Answer { get; set; }
        public TaskCompletionSource Shown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<bool> CanAsync() => Task.FromResult(true);

        public Task<HelloResult> CreateAsync(CancellationToken stop)
        {
            Asked++;
            if (Refuses)
                return Task.FromResult(new HelloResult(HelloStatus.Refused));
            Key = RSA.Create(2048);
            return Task.FromResult(new HelloResult(HelloStatus.Ok, Key.ExportSubjectPublicKeyInfo()));
        }

        public async Task<HelloResult> SignAsync(byte[] data, CancellationToken stop)
        {
            Asked++;
            if (Answer is { } answer)
            {
                Shown.TrySetResult();
                await answer.Task;
            }

            if (Waits)
            {
                Shown.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, stop);
                }
                catch (OperationCanceledException)
                {
                    return new(HelloStatus.Refused);
                }
            }

            return Refuses ? new(HelloStatus.Refused) : Key is null ? new(HelloStatus.Gone)
                : new(HelloStatus.Ok, Key.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        }

        public Task ForgetAsync()
        {
            Key = null;
            return Task.CompletedTask;
        }
    }

    private sealed class Anyone : IClientVerifier
    {
        public bool Verify(NamedPipeServerStream pipe) => true;
    }

    private readonly TempFolder _folder = new();
    private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(30));
    private readonly string _name = "PawsOff.test." + Guid.NewGuid().ToString("N");
    private readonly List<SelfEventKind> _journal = [];
    private readonly AccessGate _access;

    public HelloTests()
    {
        _access = Open();
        _access.ConfirmRecoveryKey(_access.SetPin(null, Pin).RecoveryKey!);
        _access.Happened += _journal.Add;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _access.Dispose();
        _folder.Dispose();
    }

    private AccessGate Open() => new(_folder.File("access.json"), iterations: 1);

    private static byte[] KeyOf(int bits)
    {
        using var rsa = RSA.Create(bits);
        return rsa.ExportSubjectPublicKeyInfo();
    }

    [Fact]
    public void Guard_keeps_a_key_for_each_person()
    {
        using var rsa = RSA.Create(2048);
        byte[] data = [1, 2, 3];
        var signature = rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        Assert.False(_access.SetHello("a", [1, 2, 3]));
        Assert.False(_access.SetHello("a", KeyOf(1024)));
        Assert.True(_access.SetHello("a", rsa.ExportSubjectPublicKeyInfo()));
        Assert.True(_access.CheckHello("a", data, signature));
        Assert.False(_access.CheckHello("a", [1, 2, 4], signature));
        Assert.False(_access.CheckHello("a", data, []));
        Assert.False(_access.CheckHello("b", data, signature));

        using (var again = Open())
        {
            Assert.True(again.HasHello("a"));
            Assert.Equal(PinOutcome.Ok, again.SetPin(Pin, "9052").Outcome);
            Assert.True(again.HasHello("a"));
        }

        Assert.True(_access.SetHello("a", null));
        Assert.True(_access.SetHello("a", null));
        Assert.False(_access.CheckHello("a", data, signature));
        Assert.Equal([SelfEventKind.HelloOn, SelfEventKind.HelloOff], _journal);
    }

    [Fact]
    public void Hello_needs_a_pin_first()
    {
        using var empty = new AccessGate(_folder.File("empty.json"), iterations: 1);
        Assert.False(empty.SetHello("a", KeyOf(2048)));
    }

    private async Task<PinClient> Connect(FakeHello hello)
    {
        _ = new PinServer(_access, new Anyone(), _name).RunAsync(_stop.Token);
        var window = new PinClient(_name, requireSystemServer: false, hello);
        window.Start();
        // Первый ответ стража приходит, когда связь уже есть.
        while ((await window.AskAsync(id => new Allow(id, PinAction.Decoys, Pin))).Outcome != PinOutcome.Ok)
            await Task.Delay(50, _stop.Token);
        _access.Spend(PinAction.Decoys);
        return window;
    }

    private static Task<PinResult> Pause(PinClient window) => window.AskAsync(id => new Allow(id, PinAction.Pause, HelloProof.Ask));

    [Fact]
    public async Task Hello_replaces_the_pin_for_one_action()
    {
        var hello = new FakeHello();
        using var window = await Connect(hello);
        var states = new List<bool>();
        window.HelloChanged += states.Add;

        // Windows ни о чём не спрашивает, пока PIN неверный.
        Assert.Equal(PinOutcome.Wrong, (await window.TurnHelloOnAsync("1704")).Outcome);
        Assert.Equal(0, hello.Asked);
        hello.Refuses = true;
        Assert.Equal(PinOutcome.HelloRefused, (await window.TurnHelloOnAsync(Pin)).Outcome);
        Assert.False(_access.HasHello(Me));
        hello.Refuses = false;
        Assert.Equal(PinOutcome.Ok, (await window.TurnHelloOnAsync(Pin)).Outcome);
        Assert.True(_access.HasHello(Me));
        Assert.True(window.HelloOn);

        Assert.Equal(PinOutcome.Ok, (await Pause(window)).Outcome);
        Assert.Equal(Consent.Given, _access.Spend(PinAction.Pause));
        Assert.NotEqual(Consent.Given, _access.Spend(PinAction.Pause));

        hello.Refuses = true;
        Assert.Equal(PinOutcome.HelloRefused, (await Pause(window)).Outcome);
        Assert.NotEqual(Consent.Given, _access.Ask(PinAction.Pause));
        Assert.True(window.HelloOn);

        Assert.Equal(PinOutcome.Ok, (await window.TurnHelloOffAsync()).Outcome);
        Assert.False(window.HelloOn);
        Assert.Null(hello.Key);
        Assert.Equal([true, false], states);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reset_hello_is_turned_off_and_the_pin_still_works(bool replaced)
    {
        var hello = new FakeHello();
        using var window = await Connect(hello);
        await window.TurnHelloOnAsync(Pin);

        hello.Key = replaced ? RSA.Create(2048) : null;
        Assert.Equal(PinOutcome.HelloGone, (await Pause(window)).Outcome);
        Assert.False(window.HelloOn);
        Assert.False(_access.HasHello(Me));
        Assert.NotEqual(Consent.Given, _access.Ask(PinAction.Pause));
        Assert.Equal(PinOutcome.Ok, (await window.AskAsync(id => new Allow(id, PinAction.Pause, Pin))).Outcome);
    }

    [Fact]
    public async Task Closed_window_takes_its_question_back()
    {
        var hello = new FakeHello();
        using var window = await Connect(hello);
        await window.TurnHelloOnAsync(Pin);
        hello.Waits = true;

        var asking = Pause(window);
        await hello.Shown.Task.WaitAsync(_stop.Token);
        // Второе окно свой запрос поверх первого не показывает.
        Assert.Equal(PinOutcome.HelloRefused, (await Pause(window)).Outcome);
        window.DropHello();
        Assert.Equal(PinOutcome.HelloRefused, (await asking).Outcome);
        Assert.NotEqual(Consent.Given, _access.Ask(PinAction.Pause));
    }

    [Fact]
    public async Task Second_question_does_not_spoil_the_first()
    {
        var hello = new FakeHello();
        using var window = await Connect(hello);
        await window.TurnHelloOnAsync(Pin);
        hello.Answer = new();

        var asking = Pause(window);
        await hello.Shown.Task.WaitAsync(_stop.Token);
        Assert.Equal(PinOutcome.HelloRefused, (await Pause(window)).Outcome);
        hello.Answer.SetResult();
        Assert.Equal(PinOutcome.Ok, (await asking).Outcome);
        Assert.True(window.HelloOn);
    }

    [Fact]
    public async Task Signature_fits_only_its_own_question()
    {
        using var rsa = RSA.Create(2048);
        _access.SetHello(Me, rsa.ExportSubjectPublicKeyInfo());
        var serving = new PinServer(_access, new Anyone(), _name).RunAsync(_stop.Token);
        await using var window = await PipeClient.ConnectAsync(_name, false, TimeSpan.FromSeconds(10), _stop.Token);
        async Task<T> Ask<T>(IpcMessage message) where T : IpcMessage
        {
            await window.SendAsync(message, _stop.Token);
            while (true)
            {
                if (await window.ReadAsync(_stop.Token) is T answer)
                    return answer;
            }
        }

        Allow Signed(Allow request, byte[] nonce) =>
            request with { Pin = HelloProof.Write(rsa.SignData(HelloProof.Data(nonce, request), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) };
        async Task<PinOutcome> Send(Allow request) => (await Ask<PinAnswer>(request)).Result.Outcome;

        var skip = new Allow(1, PinAction.Skip("telegram"), "");
        Assert.Equal(PinOutcome.HelloRefused, await Send(Signed(skip, new byte[HelloProof.NonceSize])));
        var nonce = (await Ask<HelloNonce>(new AskHello(2))).Nonce;
        var signed = Signed(skip, nonce);
        Assert.Equal(PinOutcome.Ok, await Send(signed));
        Assert.Equal(PinOutcome.HelloRefused, await Send(signed));
        // Без PIN ключ не подменить.
        Assert.Equal(PinOutcome.Unavailable, (await Ask<PinAnswer>(new SetHello(3, KeyOf(2048)))).Result.Outcome);

        nonce = (await Ask<HelloNonce>(new AskHello(4))).Nonce;
        Assert.Equal(PinOutcome.HelloGone, await Send(skip with { Action = PinAction.Pause, Pin = Signed(skip, nonce).Pin }));
        Assert.NotEqual(Consent.Given, _access.Ask(PinAction.Pause));
        Assert.False(_access.HasHello(Me));
        _stop.Cancel();
        await serving;
    }
}
