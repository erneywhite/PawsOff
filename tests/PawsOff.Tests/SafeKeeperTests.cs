using PawsOff.Core;
using PawsOff.Core.Safe;
using PawsOff.Ipc;
using PawsOff.Protection;

namespace PawsOff.Tests;

/// <summary>Сейф в страже без самого тома: он требует WinFsp и SYSTEM и проверяется в виртуальной машине.</summary>
public sealed class SafeKeeperTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("pawsoff").FullName;
    private readonly CancellationTokenSource _stop = new();

    public void Dispose()
    {
        _stop.Cancel();
        Directory.Delete(_folder, recursive: true);
    }

    [Theory]
    [InlineData(@"C:\", SafeProblem.BadPlace)]
    [InlineData(@"C:\Windows\Safe", SafeProblem.BadPlace)]
    [InlineData(@"C:\Program Files\Safe", SafeProblem.BadPlace)]
    [InlineData(@"C:\ProgramData\Safe", SafeProblem.BadPlace)]
    [InlineData(@"C:\Users", SafeProblem.BadPlace)]
    [InlineData(@"C:\Users\Other\Safe", SafeProblem.BadPlace)]
    [InlineData(@"C:\Users\Me", SafeProblem.BadPlace)]
    [InlineData(@"C:\Users\Me\AppData\Roaming\Telegram\Safe", SafeProblem.BadPlace)]
    [InlineData(@"C:\Users\Me\AppData\Roaming", SafeProblem.BadPlace)]
    [InlineData(@"\\server\share\Safe", SafeProblem.BadPlace)]
    [InlineData(@"C:\Users\Me\..\Safe", SafeProblem.BadPlace)]
    [InlineData(@"C:\Users\Me\OneDrive\Safe", SafeProblem.Cloud)]
    [InlineData(@"C:\Users\Me\Safe", null)]
    [InlineData(@"C:\Safe", null)]
    public void Safe_goes_only_where_it_harms_nobody(string place, string? problem) =>
        Assert.Equal(problem, SafePlace.Problem(@"C:\Users\Me", place, [@"C:\Users\Me\AppData\Roaming\Telegram"], [@"C:\Users\Me\OneDrive"]));

    [Theory]
    [InlineData("Сейф", @"C:\Users\Me\Сейф")]
    [InlineData(@"..\Сейф", null)]
    [InlineData("a:b", null)]
    [InlineData("", null)]
    public void View_is_one_name_in_the_profile(string name, string? path) => Assert.Equal(path, SafePlace.View(@"C:\Users\Me", name));

    [Fact]
    public void Renamed_interpreter_is_still_an_interpreter()
    {
        var exe = Path.Combine(_folder, "Notes.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"), exe);
        Assert.Equal(SafeProblem.Runner, SafeKeeper.Judge(exe, out _));
        Assert.Equal(SafeProblem.Runner, SafeKeeper.Judge(Path.Combine(Environment.SystemDirectory, "dllhost.exe"), out _));
        Assert.Null(SafeKeeper.Judge(Path.Combine(Environment.SystemDirectory, "notepad.exe"), out var program));
        Assert.NotNull(program);
    }

    [Fact]
    public void Phrase_is_the_same_password_however_it_was_typed()
    {
        var key = RecoveryKey.Create();
        Assert.Equal(key, RecoveryKey.Format(key.Replace("-", " ").ToLowerInvariant()));
        using var safe = SafeKey.Create();
        var file = safe.Lock(key);
        Assert.True(SafeKey.IsReadable(file));
        Assert.False(SafeKey.IsReadable(file.AsSpan(0, file.Length / 2)));
        Assert.False(SafeKey.IsReadable([]));
    }

    [Fact]
    public void New_phrase_waits_for_the_safe()
    {
        using var access = new AccessGate(Path.Combine(_folder, "access.json"), iterations: 1);
        var first = access.SetPin(null, "4071").RecoveryKey!;
        Assert.Equal(PinOutcome.Ok, access.ConfirmRecoveryKey(first).Outcome);
        var asked = new List<string>();
        var ready = false;
        access.KeyChanging = phrase =>
        {
            asked.Add(phrase);
            return ready;
        };

        var second = access.NewRecoveryKey("4071").RecoveryKey!;
        Assert.Equal(PinOutcome.Unavailable, access.ConfirmRecoveryKey(second).Outcome);
        Assert.True(access.IsCurrentKey(RecoveryKey.Hash(first)));
        ready = true;
        Assert.Equal(PinOutcome.Ok, access.ConfirmRecoveryKey(second.ToLowerInvariant()).Outcome);
        Assert.True(access.IsCurrentKey(RecoveryKey.Hash(second)));
        Assert.False(access.IsCurrentKey(RecoveryKey.Hash(first)));
        // Сейфу фраза приходит так, как её показали: это его пароль.
        Assert.Equal([second, second], asked);
    }

    [Fact]
    public void Mark_stays_the_same_whatever_happens_to_the_pin()
    {
        var path = Path.Combine(_folder, "access.json");
        int mark;
        using (var access = new AccessGate(path, iterations: 1))
        {
            mark = access.Mark!.Value;
            Assert.Equal(new AccessState(false, false), access.State);
            access.ConfirmRecoveryKey(access.SetPin(null, "4071").RecoveryKey!);
            access.Check("1704");
            access.SetPin("4071", "5082");
        }

        using (var again = new AccessGate(path, iterations: 1))
            Assert.Equal(mark, again.Mark);
        // Все метки разные на обоих языках.
        foreach (var russian in new[] { true, false })
            Assert.Equal(PinMark.Count, Enumerable.Range(0, PinMark.Count).Select(m => PinMark.Text(m, russian)).Distinct().Count());
        File.WriteAllText(path, "{");
        File.WriteAllText(path + ".bak", "{");
        using var broken = new AccessGate(path, iterations: 1);
        Assert.Null(broken.Mark);
    }

    private sealed class FakeSafe : ISafe
    {
        public readonly List<string> Calls = [];
        public SafeInfo Info { get; private set; } = SafeInfo.None;
        public event Action<SafeInfo>? Changed;
        public event Action<SafeKnock>? Knocked;
        private string? Did(string what)
        {
            Calls.Add(what);
            return null;
        }

        public string? Create(SafeOwner owner, string place, string view, string phrase, bool old) => Did($"create {place} {old}");
        public string? Open(SafeOwner owner, TimeSpan? time)
        {
            Assert.StartsWith("S-1-", owner.Sid);
            Changed?.Invoke(Info = new(SafeStatus.Open));
            return Did($"open {time?.TotalMinutes}");
        }

        public string? Extend(TimeSpan more) => SafeProblem.Limit;
        public void Close(string why)
        {
            Knocked?.Invoke(new());
            Did("close");
        }

        public void Speak(string sid, bool russian) => Did("speak " + russian);
        public string? CheckAll() => Did("check");
        public void StopCheck() => Did("stop");
        public string? Allow(SafeOwner owner, string exe) => Did("allow " + exe);
        public string? Forbid(string exe) => Did("forbid " + exe);
        public string? Forget(SafeOwner owner, string phrase) => Did("forget");
        public string? RemoveEmpty(SafeOwner owner) => Did("remove empty");
    }

    private sealed class Anyone : IClientVerifier
    {
        public bool Verify(System.IO.Pipes.NamedPipeServerStream pipe) => true;
    }

    [Fact]
    public async Task Window_opens_the_safe_with_a_pin_and_closes_without()
    {
        using var access = new AccessGate(Path.Combine(_folder, "access.json"), iterations: 1);
        var phrase = access.SetPin(null, "4071").RecoveryKey!;
        access.ConfirmRecoveryKey(phrase);
        var safe = new FakeSafe();
        var name = "PawsOff.test." + Guid.NewGuid().ToString("N");
        var serving = new PinServer(access, new Anyone(), name, safe: safe).RunAsync(_stop.Token);
        await using (var window = await PipeClient.ConnectAsync(name, false, TimeSpan.FromSeconds(10), _stop.Token))
        {
            async Task<T> Read<T>() where T : IpcMessage => Assert.IsType<T>(await window.ReadAsync(_stop.Token));
            async Task<SafeAnswer> Ask(IpcMessage message)
            {
                await window.SendAsync(message, _stop.Token);
                return await Read<SafeAnswer>();
            }

            Assert.Equal(SafeStatus.None, (await Read<SafeNow>()).Safe.Status);
            await Read<MarkNow>();
            await Read<HelloNow>();
            Assert.Equal(PinOutcome.Wrong, (await Ask(new OpenSafe(1, "1704", 15))).Pin.Outcome);
            Assert.Equal(PinOutcome.Wrong, (await Ask(new CreateSafe(2, "1704", phrase, "D", "V", false))).Pin.Outcome);
            Assert.Equal(PinOutcome.Ok, access.Check("4071").Outcome);
            Assert.Equal(SafeProblem.WrongPhrase, (await Ask(new CreateSafe(2, "4071", RecoveryKey.Create(), "D", "V", false))).Problem);
            Assert.Empty(safe.Calls);
            Assert.Null((await Ask(new CreateSafe(3, "4071", phrase, "D", "V", false))).Problem);
            // Фраза старого сейфа может быть любой, её проверит он сам.
            Assert.Null((await Ask(new CreateSafe(3, "4071", "другая", "D", "V", true))).Problem);

            await window.SendAsync(new OpenSafe(4, "4071", null), _stop.Token);
            Assert.Equal(SafeStatus.Open, (await Read<SafeNow>()).Safe.Status);
            Assert.Equal(4, (await Read<SafeAnswer>()).RequestId);
            Assert.Equal(GuardProblem.Unknown, (await Ask(new OpenSafe(5, "4071", 0))).Problem);
            Assert.Equal(SafeProblem.Limit, (await Ask(new ExtendSafe(6, 15))).Problem);
            await window.SendAsync(new CloseSafe(7), _stop.Token);
            Assert.Null((await Read<SafeKnocked>()).Knock.Exe);
            Assert.Equal(7, (await Read<SafeAnswer>()).RequestId);
            Assert.Equal(PinOutcome.Wrong, (await Ask(new AllowInSafe(8, "1704", "x.exe"))).Pin.Outcome);
            Assert.Null((await Ask(new ForbidInSafe(9, "x.exe"))).Problem);
            Assert.Null((await Ask(new CheckSafe(10, true))).Problem);
            Assert.Null((await Ask(new CheckSafe(11, false))).Problem);
            Assert.Equal(["create D False", "create D True", "open ", "close", "forbid x.exe", "check", "stop"], safe.Calls);
        }

        _stop.Cancel();
        await serving;
    }
}
