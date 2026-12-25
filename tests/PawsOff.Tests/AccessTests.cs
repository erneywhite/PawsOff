using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using PawsOff.Core;
using PawsOff.Ipc;
using PawsOff.Protection;
using PawsOff.Hosting;
using PawsOff.Service;

namespace PawsOff.Tests;

public sealed class AccessTests : IDisposable
{
    private readonly FakeTime _time = new();
    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private AccessGate Open() => new(_folder.File("access.json"), _time, iterations: 1000);

    private static void CreatePin(AccessGate gate, string pin) =>
        Assert.Equal(PinOutcome.Ok, gate.ConfirmRecoveryKey(gate.SetPin(null, pin).RecoveryKey!).Outcome);

    [Theory]
    [InlineData("1111", true)]
    [InlineData("00000000", true)]
    [InlineData("1234", true)]
    [InlineData("87654321", true)]
    [InlineData("7890", true)]
    [InlineData("2468", false)]
    [InlineData("1212", true)]
    [InlineData("123123", true)]
    [InlineData("1987", false)]
    [InlineData("2004", false)]
    [InlineData("2580", true)]
    [InlineData("4071", false)]
    [InlineData("1905831", false)]
    [InlineData("12129", false)]
    [InlineData("83017264", false)]
    public void Weak_pin_is_refused(string pin, bool weak)
    {
        Assert.Equal(weak, AccessGate.IsWeakPin(pin));
        Assert.Equal(weak ? PinOutcome.BadFormat : PinOutcome.Ok, Open().SetPin(null, pin).Outcome);
    }

    [Theory]
    [InlineData("")]
    [InlineData("407")]
    [InlineData("407182935")]
    [InlineData("40a1")]
    public void Pin_is_four_to_eight_digits(string pin) => Assert.Equal(PinOutcome.BadFormat, Open().SetPin(null, pin).Outcome);

    [Fact]
    public void Service_log_cannot_be_changed_while_it_is_open()
    {
        var path = _folder.File("service.log");
        using (var log = new ServiceLog(path, limit: 40))
        {
            log.Write("первая");
            Assert.Throws<IOException>(() => File.AppendAllText(path, "чужое"));
            Assert.Throws<IOException>(() => File.Delete(path));
            log.Write("вторая");
            log.Write("третья");
        }

        Assert.Contains("вторая", File.ReadAllText(path + ".old"));
        Assert.Contains("третья", File.ReadAllText(path));
    }

    [Fact]
    public void Three_wrong_pins_lock_even_across_a_restart()
    {
        CreatePin(Open(), "4071");
        Assert.Equal(new PinResult(PinOutcome.Wrong, 2), Open().Check("0000"));
        Assert.Equal(new PinResult(PinOutcome.Wrong, 1), Open().Check(""));
        Assert.Equal(new PinResult(PinOutcome.Locked, 0, 900), Open().Check("0000"));
        Assert.Equal(PinOutcome.Locked, Open().Check("4071").Outcome);

        _time.Advance(16 * 60);
        Assert.Equal(new PinResult(PinOutcome.Wrong, 2), Open().Check("0000"));
        Assert.Equal(PinOutcome.Ok, Open().Check("4071").Outcome);
        Assert.Equal(new PinResult(PinOutcome.Wrong, 2), Open().Check("0000"));
    }

    [Fact]
    public void Each_lock_is_longer_until_the_right_pin()
    {
        CreatePin(Open(), "4071");
        int LockUp() => Enumerable.Range(0, 3).Select(_ => Open().Check("0000")).ToArray()[^1].RetrySeconds;
        foreach (var minutes in new[] { 15, 60, 240, 480, 480 })
        {
            Assert.Equal(minutes * 60, LockUp());
            _time.Advance(minutes * 60 - 5);
            Assert.Equal(PinOutcome.Locked, Open().Check("4071").Outcome);
            _time.Advance(10);
        }

        Assert.Equal(PinOutcome.Ok, Open().Check("4071").Outcome);
        Assert.Equal(15 * 60, LockUp());
    }

    [Fact]
    public void Pin_is_changed_only_with_the_old_one()
    {
        var gate = Open();
        Assert.Equal(PinOutcome.BadFormat, gate.SetPin(null, "12a4").Outcome);
        Assert.Equal(PinOutcome.BadFormat, gate.SetPin(null, "١٢٣٤").Outcome);
        CreatePin(gate, "4071");
        Assert.Equal(PinOutcome.Wrong, gate.SetPin(null, "5083").Outcome);
        Assert.Equal(PinOutcome.Ok, gate.SetPin("4071", "5083").Outcome);
        Assert.Equal(PinOutcome.Ok, gate.Check("5083").Outcome);
    }

    [Fact]
    public void Damaged_file_does_not_let_anyone_choose_a_new_pin()
    {
        File.WriteAllText(_folder.File("access.json"), "{ broken");
        var gate = Open();
        Assert.True(gate.State.HasPin);
        Assert.Equal(PinOutcome.Unavailable, gate.SetPin(null, "4071").Outcome);
        Assert.Equal(PinOutcome.Unavailable, gate.Check("4071").Outcome);
    }

    [Fact]
    public void Damaged_file_is_replaced_by_its_copy()
    {
        var key = "";
        using (var gate = Open())
        {
            key = gate.SetPin(null, "4071").RecoveryKey!;
            gate.ConfirmRecoveryKey(key);
        }

        // Установка, где копий ещё не делали.
        File.Delete(_folder.File("access.json.bak"));
        Open().Dispose();
        File.WriteAllBytes(_folder.File("access.json"), new byte[100]);
        using (var gate = Open())
        {
            Assert.True(gate.CheckRecoveryKey(key));
            Assert.Equal(PinOutcome.Ok, gate.Check("4071").Outcome);
        }

        File.Delete(_folder.File("access.json"));
        using (var gate = Open())
            Assert.Equal(PinOutcome.Wrong, gate.Check("0000").Outcome);
    }

    [Fact]
    public void Moving_the_clock_does_not_end_the_pause_or_prolong_a_permission()
    {
        using var gate = Open();
        gate.ConfirmRecoveryKey(gate.SetPin(null, "4071").RecoveryKey!);
        gate.Allow(PinAction.Pause, "4071");
        _time.Shift = TimeSpan.FromHours(-5);
        _time.Advance(AccessGate.PermitHolds.TotalSeconds + 1);
        Assert.False(gate.IsAllowed(PinAction.Pause));
        for (var i = 0; i < AccessGate.MaxAttempts; i++)
            gate.Check("0000");
        _time.Shift = TimeSpan.FromDays(3);
        Assert.Equal(PinOutcome.Locked, gate.Check("4071").Outcome);
        _time.Advance(AccessGate.Pauses[0].TotalSeconds + 1);
        Assert.Equal(PinOutcome.Ok, gate.Check("4071").Outcome);
    }

    [Fact]
    public void New_recovery_key_works_only_after_it_is_confirmed()
    {
        var gate = Open();
        Assert.Equal(PinOutcome.NotSet, gate.NewRecoveryKey("4071").Outcome);
        var first = gate.SetPin(null, "4071").RecoveryKey!;
        Assert.Equal(new AccessState(false, false), gate.State);
        Assert.False(File.Exists(_folder.File("access.json")));
        Assert.Equal(PinOutcome.NotSet, gate.Check("4071").Outcome);
        Assert.False(gate.CheckRecoveryKey(first));
        Assert.Equal(PinOutcome.Wrong, gate.ConfirmRecoveryKey(first[^4..]).Outcome);
        Assert.Equal(PinOutcome.Ok, gate.ConfirmRecoveryKey($" {first.Replace("-", " ").ToLowerInvariant()}\n").Outcome);
        Assert.Equal(new AccessState(true, true), Open().State);
        Assert.Equal(PinOutcome.Ok, gate.Check("4071").Outcome);
        Assert.Null(gate.SetPin("4071", "4071").RecoveryKey);

        var second = gate.NewRecoveryKey("4071").RecoveryKey!;
        Assert.True(Open().CheckRecoveryKey(first.Replace("-", " ").ToLowerInvariant()));
        Assert.False(Open().CheckRecoveryKey(second));
        Assert.DoesNotContain(first[..4], File.ReadAllText(_folder.File("access.json")));
    }

    [Theory]
    [InlineData(" {0}")]
    [InlineData("{0} ")]
    [InlineData("\t{0}\r\n")]
    [InlineData("\u200B{0}\uFEFF")]
    [InlineData("\u00A0\"{0}\"")]
    [InlineData("«{0}».")]
    public void Recovery_key_survives_junk_around_it(string format)
    {
        var gate = Open();
        var key = gate.SetPin(null, "4071").RecoveryKey!;
        var pasted = string.Format(format, key.Replace("-", " \u2011 "));
        Assert.Equal(PinOutcome.Ok, gate.ConfirmRecoveryKey(pasted).Outcome);
        Assert.True(RecoveryKey.IsWellFormed(pasted));
        Assert.True(gate.CheckRecoveryKey(pasted));
        Assert.False(gate.CheckRecoveryKey(pasted + "Ж"));
        Assert.False(gate.CheckRecoveryKey(pasted + "7"));
    }

    [Fact]
    public void Recovery_key_catches_typos()
    {
        for (var i = 0; i < 200; i++)
        {
            var key = RecoveryKey.Create();
            Assert.Matches("^([0-9A-HJKMNP-TV-Z]{4}-){6}[0-9A-HJKMNP-TV-Z]{4}$", key);
            Assert.True(RecoveryKey.IsWellFormed(key));
        }

        var one = RecoveryKey.Create();
        var typos = Enumerable.Range(0, one.Length).Where(i => one[i] != '-')
            .Count(i => RecoveryKey.IsWellFormed(one[..i] + (one[i] == '7' ? '8' : '7') + one[(i + 1)..]));
        Assert.InRange(typos, 0, 2);
    }

    [Fact]
    public async Task Emergency_pipe_dismantles_only_with_the_right_key()
    {
        var gate = Open();
        var key = gate.SetPin(null, "4071").RecoveryKey!;
        var calls = 0;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var server = new RecoveryServer(gate, () => { calls++; return []; }, _ => { }).RunAsync(stop.Token);

        async Task<string> Ask(string text)
        {
            await using var pipe = new NamedPipeClientStream(".", PipeAddress.Find(RecoveryServer.PipeName), PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(stop.Token);
            await using var writer = new StreamWriter(pipe) { AutoFlush = true, NewLine = "\n" };
            await writer.WriteLineAsync(text);
            return await new StreamReader(pipe).ReadLineAsync(stop.Token) ?? "";
        }

        Assert.Equal("NOKEY", await Ask(key));
        gate.ConfirmRecoveryKey(key);
        Assert.Equal("WRONG", await Ask(RecoveryKey.Create()));
        Assert.Equal(0, calls);
        Assert.Equal("OK", await Ask(key));
        Assert.True(await server);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Emergency_pipe_tells_what_went_wrong_without_words()
    {
        var gate = Open();
        var key = gate.SetPin(null, "4071").RecoveryKey!;
        gate.ConfirmRecoveryKey(key);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var cut = new RecoveryProblem(RecoveryTrouble.SafeCut, "a\tb.bin");
        var kept = new RecoveryProblem(RecoveryTrouble.Kept, @"C:\view", @"C:\real", "подробность для журнала");

        async Task<string[]> Ask(params RecoveryProblem[] folders)
        {
            var server = new RecoveryServer(gate, () => folders, _ => { }, () => (@"D:\Сейф", [cut])).RunAsync(stop.Token);
            await using var pipe = new NamedPipeClientStream(".", PipeAddress.Find(RecoveryServer.PipeName), PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(stop.Token);
            await pipe.WriteAsync(System.Text.Encoding.UTF8.GetBytes(key + "\n"), stop.Token);
            var text = await new StreamReader(pipe).ReadToEndAsync(stop.Token);
            Assert.True(await server);
            return text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }

        // Оборванную запись повтор команды не вернёт, так что это не сбой.
        Assert.Equal([@"SAFE D:\Сейф", "PROBLEM SafeCut\ta b.bin\t", "OK"], await Ask());
        var lines = await Ask(kept);
        Assert.Equal("FAIL", lines[^1]);
        Assert.Equal(kept with { Detail = "" }, RecoveryProblem.Parse(lines[1]["PROBLEM ".Length..]));
        Assert.Null(RecoveryProblem.Parse("непонятное"));
    }

    [Fact]
    public void Folder_returns_to_its_place_with_ordinary_rights()
    {
        var (real, view, mount) = (_folder.File("real"), _folder.File("view"), _folder.File("mount"));
        Directory.CreateDirectory(Path.Combine(real, "inner"));
        Directory.CreateDirectory(mount);
        File.WriteAllText(Path.Combine(real, "inner", "a.txt"), "data");
        var closed = new DirectorySecurity();
        closed.SetAccessRuleProtection(true, false);
        closed.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(real).SetAccessControl(closed);
        SystemFolders.CreateLink(view, mount);

        Assert.Null(VaultRestore.Run(real, view, mount));

        Assert.Equal("data", File.ReadAllText(Path.Combine(view, "inner", "a.txt")));
        Assert.False(Directory.Exists(real));
        Assert.True(Directory.Exists(mount));
        var rights = new DirectoryInfo(view).GetAccessControl();
        Assert.False(rights.AreAccessRulesProtected);
        Assert.Empty(rights.GetAccessRules(true, false, typeof(SecurityIdentifier)));
        Assert.Null(VaultRestore.Run(real, view, mount));
    }

    [Fact]
    public void Lost_data_folder_is_reported_and_the_link_stays()
    {
        var (view, mount) = (_folder.File("view"), _folder.File("mount"));
        Directory.CreateDirectory(mount);
        SystemFolders.CreateLink(view, mount);
        Assert.NotNull(VaultRestore.Run(_folder.File("real"), view, mount));
        Assert.Equal(mount, SystemFolders.LinkTarget(view));
        Directory.Delete(view);
    }
}
