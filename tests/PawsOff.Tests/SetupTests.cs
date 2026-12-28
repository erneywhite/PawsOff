using PawsOff.App;
using PawsOff.Core;
using PawsOff.Setup;

namespace PawsOff.Tests;

public sealed class SetupTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("pawsoff-setup").FullName;
    private readonly List<string> _log = [];

    public void Dispose() => Directory.Delete(_root, true);

    // 1062: уже остановлена, 1053: не ответила, 1052: не принимает просьбу, 1061: сейчас не может, 5: нет прав.
    [Theory]
    [InlineData(1062, 0, true)]
    [InlineData(1053, 0, true)]
    [InlineData(1052, 9_000, false)]
    [InlineData(1052, 10_000, true)]
    [InlineData(1061, 59_000, false)]
    [InlineData(1061, 60_000, true)]
    [InlineData(5, 100_000, false)]
    public void Hung_service_may_be_stopped_by_force(int error, long waited, bool force) =>
        Assert.Equal(force, ServiceControl.MayForce(error, waited, TimeSpan.FromSeconds(60)));

    private SetupResult Run(CancellationToken stop, params SetupStep[] steps) => new StepRunner(steps, (_, _) => { }, _log.Add).Run(stop);

    [Fact]
    public void Removal_cannot_be_cancelled_or_undone_once_the_folders_are_back()
    {
        var undone = false;
        using var stop = new CancellationTokenSource();
        var done = false;
        var result = new StepRunner(
        [
            new(SetupPart.Files, c => c.OnFail("программы", () => undone = true)),
            new(SetupPart.CheckDriver, c => { c.Commit(); stop.Cancel(); }),
            new(SetupPart.Driver, _ => done = true),
            new(SetupPart.Open, _ => throw new SetupException(SetupProblem.FolderKept, "нет")),
        ], (_, _) => { }, _log.Add, lastCancel: SetupPart.Files).Run(stop.Token);
        Assert.Equal((SetupEnd.Failed, SetupProblem.FolderKept, true, false), (result.End, result.Problem, done, undone));

        result = new StepRunner([new(SetupPart.Files, _ => { }), new(SetupPart.CheckDriver, _ => Assert.Fail("после отмены"))], (_, _) => { }, _log.Add, SetupPart.Files).Run(stop.Token);
        Assert.Equal(SetupEnd.Cancelled, result.End);
    }

    [Fact]
    public void Data_not_given_back_and_the_only_safe_key_are_never_erased()
    {
        string Put(string path)
        {
            var file = Path.Combine(_root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "1");
            return file;
        }

        var disk = Path.Combine(_root, "d");
        var data = new ProgramData(_root, [disk]);
        var place = Path.Combine(_root, "сейф");
        string[] ours = [Put(@"PawsOff\service.log"), Put(@"PawsOff\quarantine\a.bin")];
        string[] theirs = [Put(@"PawsOff\vaults\tg\key_datas"), Put(@"d\PawsOffVaults\edge\Cookies"), Put(@"PawsOff\safe\masterkey.cryptomator"), Put(@"PawsOff\safe.json")];
        Directory.CreateDirectory(Path.Combine(_root, @"PawsOff\vaults\empty"));
        Assert.Equal(2, data.Kept().Count);
        Assert.Equal(4, data.Erase(place).Count);
        Assert.All(ours, f => Assert.False(File.Exists(f)));
        Assert.All(theirs, f => Assert.True(File.Exists(f)));

        // Данные вернулись, а сейф открывается и без нас.
        Directory.Delete(Path.Combine(_root, @"PawsOff\vaults\tg"), true);
        Directory.Delete(Path.Combine(disk, @"PawsOffVaults\edge"), true);
        Put(@"сейф\masterkey.cryptomator");
        Assert.Equal(2, data.Erase(null).Count);
        Assert.Empty(data.Erase(place));
        Assert.False(Directory.Exists(data.Folder));
        Assert.False(Directory.Exists(Path.Combine(disk, "PawsOffVaults")));
        Assert.True(Directory.Exists(place));
        Assert.Empty(data.Erase(null));
    }

    [Theory]
    [InlineData(RecoveryTrouble.Kept, true)]
    [InlineData(RecoveryTrouble.OtherDisk, true)]
    [InlineData(RecoveryTrouble.Rights, true)]
    [InlineData(RecoveryTrouble.SafeRights, true)]
    [InlineData(RecoveryTrouble.Missing, false)]
    [InlineData(RecoveryTrouble.Frozen, false)]
    [InlineData(RecoveryTrouble.SafeCut, false)]
    public void Only_unreturned_data_stops_the_removal(RecoveryTrouble kind, bool stops) => Assert.Equal(stops, RemovalInstall.Stops(new(kind, "x")));

    [Fact]
    public void Failed_step_undoes_everything_from_the_end()
    {
        var undone = new List<string>();
        var result = Run(default,
            new(SetupPart.Files, c => c.OnFail("a", () => undone.Add("a"))),
            new(SetupPart.Driver, c => c.OnFail("b", () => { undone.Add("b"); throw new IOException("занято"); })),
            new(SetupPart.Guard, c =>
            {
                c.OnFail("c", () => undone.Add("c"));
                throw new SetupException(SetupProblem.Service, "нет", 5);
            }),
            new(SetupPart.Service, _ => undone.Add("лишний шаг")));
        Assert.Equal(["c", "b", "a"], undone);
        Assert.Equal(new(SetupEnd.Failed, SetupPart.Guard, SetupProblem.Service, "нет", 5, Clean: false), result);
    }

    [Fact]
    public void Can_be_cancelled_only_before_the_services()
    {
        using var stop = new CancellationTokenSource();
        var undone = false;
        var result = Run(stop.Token, new(SetupPart.Files, c => { c.OnFail("a", () => undone = true); stop.Cancel(); }), new(SetupPart.Driver, _ => Assert.Fail("после отмены")));
        Assert.True(undone);
        Assert.Equal(SetupEnd.Cancelled, result.End);
        Assert.True(result.Clean);

        using var late = new CancellationTokenSource();
        result = Run(late.Token, new(SetupPart.Guard, _ => late.Cancel()), new(SetupPart.Service, _ => { }), new(SetupPart.Open, _ => { }));
        Assert.Equal(SetupEnd.Done, result.End);
    }

    [Fact]
    public void Full_disk_is_named_whatever_step_meets_it()
    {
        var result = Run(default, new SetupStep(SetupPart.Files, _ => throw new IOException("мало места", unchecked((int)0x80070070))));
        Assert.Equal(SetupProblem.NoSpace, result.Problem);
        Assert.Equal(SetupEnd.Reboot, Run(default, new SetupStep(SetupPart.Driver, c => c.NeedsReboot = true)).End);
    }

    private (ProgramFolder Folder, string Target) Program()
    {
        var (source, target) = (Path.Combine(_root, "from"), Path.Combine(_root, "PawsOff"));
        Directory.CreateDirectory(Path.Combine(source, "Guard", "empty"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "новый");
        File.WriteAllText(Path.Combine(source, "Guard", "b.txt"), "страж");
        return (new(source, target), target);
    }

    [Fact]
    public void Files_are_put_in_place_and_nothing_is_left_beside()
    {
        var (folder, target) = Program();
        var shares = new List<double>();
        var result = new StepRunner([new(SetupPart.Files, folder.Install)], (_, share) => shares.Add(share), _log.Add).Run(default);
        folder.Forget();
        Assert.Equal(SetupEnd.Done, result.End);
        Assert.Equal("страж", File.ReadAllText(Path.Combine(target, "Guard", "b.txt")));
        Assert.True(Directory.Exists(Path.Combine(target, "Guard", "empty")));
        Assert.Equal(shares.Order(), shares);
        Assert.Equal(["PawsOff", "from"], Directory.GetDirectories(_root).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Check_names_missing_changed_and_extra_files()
    {
        var (ours, theirs) = (Path.Combine(_root, "ours"), Path.Combine(_root, "theirs"));
        void Put(string folder, string name, string text)
        {
            var file = Path.Combine(folder, name);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        }

        foreach (var name in new[] { "same.dll", "gone.dll", @"Guard\cut.dll", "sameSize.dll" })
            Put(ours, name, "12345");
        Put(theirs, "SAME.dll", "12345");
        Put(theirs, @"Guard\cut.dll", "123");
        Put(theirs, "sameSize.dll", "12340");
        Put(theirs, "version.dll", "x");
        Assert.Equal([new(FaultKind.FileMissing, "gone.dll"), new(FaultKind.FileExtra, "version.dll")], SetupCheck.Files(ours, theirs).Where(f => f.Kind != FaultKind.FileChanged));
        Assert.Equal([@"Guard\cut.dll", "sameSize.dll"], SetupCheck.Files(ours, theirs).Where(f => f.Kind == FaultKind.FileChanged).Select(f => f.What).Order());
        Assert.Empty(SetupCheck.Files(ours, ours));
        Assert.Equal(4, SetupCheck.Files(ours, Path.Combine(_root, "none")).Count);
    }

    [Fact]
    public void Program_checks_itself_against_its_list()
    {
        var folder = Path.Combine(_root, "program");
        Directory.CreateDirectory(Path.Combine(folder, "Guard"));
        foreach (var name in new[] { "a.dll", "b.dll", @"Guard\c.dll" })
            File.WriteAllText(Path.Combine(folder, name), name);
        Assert.Equal([new(FaultKind.FileMissing, SetupCheck.ListName)], SetupCheck.Listed(folder));
        var lines = new[] { "a.dll", "b.dll", @"Guard\c.dll" }.Select(n => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(folder, n)))) + "  " + n).ToArray();
        var list = Path.Combine(folder, SetupCheck.ListName);
        File.WriteAllLines(list, [.. lines, "end"]);
        Assert.Empty(SetupCheck.Listed(folder));
        File.Delete(Path.Combine(folder, "a.dll"));
        File.WriteAllText(Path.Combine(folder, "b.dll"), "B");
        File.WriteAllText(Path.Combine(folder, "x.dll"), "");
        Assert.Equal([new(FaultKind.FileMissing, "a.dll"), new(FaultKind.FileChanged, "b.dll"), new(FaultKind.FileExtra, "x.dll")], SetupCheck.Listed(folder));
        File.WriteAllLines(list, lines[..2]);
        Assert.Equal([new(FaultKind.FileChanged, SetupCheck.ListName)], SetupCheck.Listed(folder));
    }

    [Theory]
    [InlineData("OK\n", KeyOutcome.Ok)]
    [InlineData("WRONG\n", KeyOutcome.Wrong)]
    [InlineData("NOKEY\n", KeyOutcome.NotSet)]
    [InlineData("PROBLEM Settings\tC:\\x\t\nFAIL\n", KeyOutcome.Settings)]
    [InlineData("", KeyOutcome.Unavailable)]
    public async Task Only_a_plain_ok_opens_the_files(string answer, KeyOutcome expected) =>
        Assert.Equal(expected, await KeyUnlock.ReadAsync(new StringReader(answer), default));

    [Fact]
    public void Previous_files_come_back_when_a_later_step_fails()
    {
        var (folder, target) = Program();
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "a.txt"), "прежний");
        File.SetAttributes(Path.Combine(target, "a.txt"), FileAttributes.ReadOnly);
        var result = Run(default, new(SetupPart.Files, folder.Install), new(SetupPart.Driver, _ =>
        {
            Assert.Equal("новый", File.ReadAllText(Path.Combine(target, "a.txt")));
            throw new InvalidOperationException("дальше не вышло");
        }));
        Assert.True(result.Clean, string.Join('\n', _log));
        Assert.Equal("прежний", File.ReadAllText(Path.Combine(target, "a.txt")));
        Assert.False(Directory.Exists(Path.Combine(target, "Guard")));
        Assert.Equal(["PawsOff", "from"], Directory.GetDirectories(_root).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        File.SetAttributes(Path.Combine(target, "a.txt"), FileAttributes.Normal);
    }

    [Fact]
    public void Old_program_works_until_the_swap_and_a_torn_swap_is_mended()
    {
        var (folder, target) = Program();
        // Прошлое обновление оборвалось между двумя переездами.
        Directory.CreateDirectory(target + ".old");
        File.WriteAllText(Path.Combine(target + ".old", "a.txt"), "прежний");
        var result = Run(default, new(SetupPart.CheckDriver, c =>
        {
            folder.Copy(c);
            Assert.False(Directory.Exists(target));
        }), new(SetupPart.Driver, folder.Swap), new(SetupPart.Guard, _ => throw new InvalidOperationException("не запустилась")));
        Assert.True(result.Clean, string.Join('\n', _log));
        Assert.Equal("прежний", File.ReadAllText(Path.Combine(target, "a.txt")));
        Assert.Equal(["PawsOff", "from"], Directory.GetDirectories(_root).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    private sealed class Clock : TimeProvider
    {
        public long Milliseconds = 1_000_000;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }

    [Fact]
    public void Update_permit_outlives_the_guard_but_not_ten_minutes_or_a_reboot()
    {
        var file = Path.Combine(_root, "update.txt");
        var clock = new Clock();
        Assert.Equal(TimeSpan.Zero, new PawsOff.Hosting.UpdatePermit(file, clock).Left);
        new PawsOff.Hosting.UpdatePermit(file, clock).Give();
        clock.Milliseconds += 60_000;
        var permit = new PawsOff.Hosting.UpdatePermit(file, clock);
        Assert.Equal(TimeSpan.FromMinutes(9), permit.Left);
        clock.Milliseconds += 9 * 60_000;
        Assert.Equal(TimeSpan.Zero, permit.Left);
        clock.Milliseconds = 5_000;
        Assert.Equal(TimeSpan.Zero, permit.Left);
        permit.Give();
        Assert.True(permit.Left > TimeSpan.Zero);
        permit.Take();
        Assert.Equal(TimeSpan.Zero, permit.Left);
        File.WriteAllText(file, "мусор");
        Assert.Equal(TimeSpan.Zero, permit.Left);
        // Негодное страж убирает при запуске, иначе после перезагрузки оно однажды снова подошло бы по времени.
        permit.TryTake();
        Assert.False(File.Exists(file));
        permit.TryTake();
    }

    [Fact]
    public void Program_of_another_windows_session_is_left_to_its_owner()
    {
        PawsOff.Core.OpenProgram Edge(int pid) => new("edge", "Edge", PawsOff.Core.ProgramKind.Browser, [Environment.ProcessId, pid]);
        Assert.False(PawsOff.App.Backend.ProgramExit.IsLeftToHuman(Edge(Environment.ProcessId)));
        // System живёт в сеансе служб.
        Assert.True(PawsOff.App.Backend.ProgramExit.IsLeftToHuman(Edge(4)));
    }

    [Theory]
    [InlineData(PawsOff.Core.ProgramKind.Browser, "edge", "\"C:\\e\\msedge.exe\" https://a.lv", "--restore-last-session")]
    [InlineData(PawsOff.Core.ProgramKind.Browser, "edge", "\"C:\\e\\msedge.exe\"", "--no-startup-window", false)]
    [InlineData(PawsOff.Core.ProgramKind.Discord, "discord", null, "--start-minimized", false)]
    [InlineData(PawsOff.Core.ProgramKind.Browser, "firefox", "\"C:\\f\\firefox.exe\"", "")]
    [InlineData(PawsOff.Core.ProgramKind.Telegram, "tg", "\"C:\\t\\Telegram.exe\" -workdir D:\\tg", "-workdir D:\\tg")]
    [InlineData(PawsOff.Core.ProgramKind.Game, "steam", "\"C:\\s\\steam.exe\"", "-silent")]
    [InlineData(PawsOff.Core.ProgramKind.Discord, "discord", null, "")]
    public void Programs_come_back_the_way_they_were(PawsOff.Core.ProgramKind kind, string id, string? line, string expected, bool shown = true) =>
        Assert.Equal(expected, PawsOff.App.Backend.ProgramExit.ReturnArguments(new(id, id, kind, [1]), line, shown));

    [Theory]
    [InlineData(null, false)]
    [InlineData("2.1.25156", false)]
    [InlineData("2.2.26323", true)]
    [InlineData("2.3.27001", true)]
    public void Newer_driver_is_left_alone(string? installed, bool enough) =>
        Assert.Equal(enough, WinFspDriver.IsEnough(installed is null ? null : Version.Parse(installed)));

    [Fact]
    public void Damaged_driver_package_is_refused()
    {
        var file = Path.Combine(_root, WinFspDriver.FileName);
        File.WriteAllText(file, "не тот");
        Assert.Equal(SetupProblem.Driver, Assert.Throws<SetupException>(new WinFspDriver(file).Check).Problem);
    }

    [Fact]
    public void Paw_part_is_full_only_when_its_step_is_over()
    {
        var pour = new SetupPour();
        pour.Report(SetupPart.Files, 0);
        for (var i = 0; i < 2000; i++)
            pour.Tick(16);
        Assert.Equal(0, pour.Shown);
        Assert.InRange(pour.Level(SetupPart.Files), 0.8, 0.95);

        // Установка убежала вперёд: показ догоняет по одной части и дальше неё не заходит.
        pour.Report(SetupPart.Guard, 0.5);
        var seen = new List<int>();
        for (var i = 0; i < 500; i++)
        {
            pour.Tick(16);
            if (seen.LastOrDefault(-1) != pour.Shown)
                seen.Add(pour.Shown);
        }

        Assert.Equal([0, 1, 2, 3], seen);
        Assert.Equal(1, pour.Level(SetupPart.Driver));
        Assert.Equal(0, pour.Level(SetupPart.Service));
        Assert.False(pour.IsFull);
        pour.Report(SetupPart.Open, 1);
        for (var i = 0; i < 500; i++)
            pour.Tick(16);
        Assert.False(pour.IsFull);
        pour.Finish();
        pour.Tick(16);
        Assert.True(pour.IsFull);
        pour.Tick(16);
    }
}
