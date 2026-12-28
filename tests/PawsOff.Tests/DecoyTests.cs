using System.Diagnostics;
using PawsOff.Core;
using PawsOff.Core.Catalog;
using PawsOff.Protection;

namespace PawsOff.Tests;

public sealed class DecoyTests : IDisposable
{
    private readonly TempFolder _folder = new();
    private readonly List<Process> _started = [];
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
    private const string Roaming = @"C:\Users\u\AppData\Roaming";
    private static readonly string[] Free = [.. DecoyPlan.All.Select(p => p.Id)];

    [Theory]
    [InlineData(true, 0x1u, DecoyAnswer.Pass)] // список папки
    [InlineData(false, 0x80u, DecoyAnswer.Pass)] // размер и дата
    [InlineData(false, 0x120089u, DecoyAnswer.Theft)] // обычное чтение
    [InlineData(false, 0x20u, DecoyAnswer.Theft)]
    [InlineData(false, 0x12019Fu, DecoyAnswer.Leave)] // чтение и запись: так открывает сама программа
    [InlineData(false, 0x10000u, DecoyAnswer.Leave)]
    [InlineData(true, 0x2u, DecoyAnswer.Leave)]
    [InlineData(false, GuardedVolume.Creating | 0x1u, DecoyAnswer.Leave)]
    [InlineData(false, 0x100u, DecoyAnswer.Deny)]
    public void Only_reading_is_theft(bool folder, uint access, DecoyAnswer answer) => Assert.Equal(answer, DecoyRule.Of(folder, access));

    [Fact]
    public void Set_is_random_and_changes_one_at_a_time()
    {
        var random = new Random(1);
        var state = new DecoyState { Enabled = true }.Next(Free, "S-1", id => @"C:\u\" + id, Now, random);
        Assert.InRange(state.Count, 2, Free.Length - 1);
        Assert.Equal(state.Count, state.Placed.Count);
        Assert.All(state.Placed, p => Assert.True(p.Born < Now.AddDays(-39)));
        Assert.InRange(state.NextChange, Now.AddDays(14), Now.AddDays(42));

        // Срок не вышел: набор тот же.
        Assert.Equal(state.Placed, state.Next(Free, "S-1", id => id, Now.AddDays(1), random).Placed);
        var later = state.Next(Free, "S-1", id => @"C:\u\" + id, state.NextChange, random);
        Assert.Equal(state.Count, later.Placed.Count);
        Assert.Single(later.Placed.Except(state.Placed));

        // Менять не на что: остаётся прежняя. Мест нет совсем: приманок нет.
        string[] same = [.. state.Placed.Select(p => p.Id)];
        Assert.Equal(same.Order(), state.Next(same, "S-1", id => id, state.NextChange, random).Placed.Select(p => p.Id).Order());
        Assert.Empty(new DecoyState().Next([], "S-1", id => id, Now, random).Placed);

        var sets = Enumerable.Range(0, 30).Select(i => string.Join(',', new DecoyState().Next(Free, "S-1", id => id, Now, new Random(i)).Placed.Select(p => p.Id).Order()));
        Assert.True(sets.Distinct().Count() > 3);
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\rundll32.exe", true)]
    [InlineData(@"C:\Program Files\dotnet\dotnet.exe", true)]
    [InlineData(@"C:\Windows\System32\cmd.exe", true)]
    [InlineData(@"C:\Windows\System32\Robocopy.exe", false)]
    public void Signature_does_not_speak_for_those_who_run_other_code(string path, bool runner) => Assert.Equal(runner, TheftSignsReader.IsRunner(path));

    [Fact]
    public void Plans_are_in_the_catalog_and_one_level_deep()
    {
        var profile = ProfileEnvironment.For(@"C:\Users\u");
        Assert.All(DecoyPlan.All, p =>
        {
            Assert.Contains(ProgramCatalog.Load(), e => e.Id == p.Id);
            Assert.Contains(Path.GetDirectoryName(profile.Expand(p.Place)), new[] { profile.AppData, profile.LocalAppData });
        });
        var telegram = DecoyPlan.All.Single(p => p.Id == "telegram");
        Assert.True(telegram.IsItsOwn(@"C:\t\td-setup-win-x64-7.5.3.tmp") && telegram.IsItsOwn(@"C:\t\Telegram.exe") && !telegram.IsItsOwn(@"C:\t\a.exe"));
        Assert.True(telegram.IsFolder(@"\") && telegram.IsFolder(@"\tdata") && !telegram.IsFolder(@"\tdata\key_datas"));
    }

    [Fact]
    public void State_survives_the_settings_file()
    {
        var path = _folder.File("guard.json");
        var state = new DecoyState { Enabled = true }.Next(Free, "S-1", id => @"C:\u\" + id, Now, new Random(1));
        new GuardConfig { Decoys = state }.Save(path);
        Assert.Equivalent(state, GuardConfig.Load(path).Decoys, strict: true);
        File.WriteAllText(path, "{}");
        Assert.True(GuardConfig.Load(path).Decoys.Enabled);
    }

    [Fact]
    public void Link_takes_only_an_empty_place_and_removes_only_itself()
    {
        var (target, other, link) = (_folder.File("target"), _folder.File("other"), _folder.File("link"));
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "a.txt"), "a");
        SystemFolders.CreateNewLink(link, target, Now.AddDays(-100));
        Assert.Equal(Now.AddDays(-100).UtcDateTime, Directory.GetCreationTimeUtc(link));
        Assert.True(File.Exists(Path.Combine(link, "a.txt")));

        Assert.False(SystemFolders.RemoveLink(link, other));
        Assert.True(SystemFolders.RemoveLink(link, target));
        Assert.False(Directory.Exists(link));
        Assert.True(File.Exists(Path.Combine(target, "a.txt")));

        Directory.CreateDirectory(link);
        Assert.Throws<IOException>(() => SystemFolders.CreateNewLink(link, target, Now));
        Assert.False(SystemFolders.RemoveLink(link, target));
        Assert.True(Directory.Exists(link));
    }

    [Fact]
    public void Scan_does_not_see_a_decoy()
    {
        const string place = Roaming + @"\Exodus";
        var disk = new FakeFileSystem().File(place + @"\exodus.wallet\seed.seco").File(Roaming + @"\Other\a");
        var hiding = new HidingFileSystem(disk, [place]);
        Assert.Null(hiding.GetAttributes(place + @"\exodus.wallet"));
        Assert.Empty(hiding.GetNames(place));
        Assert.Equal(["Other"], hiding.GetNames(Roaming));
        Assert.NotNull(hiding.GetAttributes(Roaming + @"\Other"));
        var map = new VaultMap([new("exodus", place, "", "", "S-1", false, false, Decoy: true)]);
        Assert.Equal([place], map.Decoys);
        Assert.Empty(map.Places);
        Assert.Empty(map.Owners);
    }

    [Fact]
    public void Script_is_blamed_on_the_unsigned_program_that_started_it()
    {
        // Копия cmd с испорченной подписью запускает настоящий cmd, а тот ping.
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var loader = _folder.File("loader.exe");
        File.WriteAllBytes(loader, [.. File.ReadAllBytes(cmd), 0]);
        var root = Start(loader, $"/c {cmd} /c ping -n 30 127.0.0.1");
        var ping = Child(Child(root.Id, "cmd"), "PING");
        Assert.Equal(root.Id, DecoyRule.Culprits(ping)[0]);

        // Самого загрузчика спрашивать не о ком.
        Assert.Equal([root.Id], DecoyRule.Culprits(root.Id));
    }

    [Fact]
    public void Script_on_a_decoy_is_frozen_and_an_installed_tool_is_not()
    {
        using var incidents = new Incidents(new GuardSettings(), new FirstSeen(_folder.File("seen.json")), new QuarantineStore(_folder.File("q")));
        var script = Start(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c ping -n 30 127.0.0.1");
        incidents.Report(script.Id, new Rejection(DenialReason.Decoy), "exodus", @"C:\u\seed.seco");
        Assert.Contains(incidents.Frozen, f => f.Pid == script.Id);
        Assert.Equal(GuardActionResult.Ok, incidents.Apply(incidents.Frozen.Single(f => f.Pid == script.Id), UserDecision.Quarantine));
        Assert.True(File.Exists(Path.Combine(Environment.SystemDirectory, "cmd.exe")));

        var tool = Start(Path.Combine(Environment.SystemDirectory, "ping.exe"), "-n 30 127.0.0.1");
        incidents.Report(tool.Id, new Rejection(DenialReason.Decoy), "exodus", @"C:\u\seed.seco");
        Assert.DoesNotContain(incidents.Frozen, f => f.Pid == tool.Id);

        // У настоящей папки правило прежнее: сценарию хватает отказа.
        var other = Start(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c ping -n 30 127.0.0.1");
        incidents.Report(other.Id, new Rejection(DenialReason.OtherProgram), "telegram", @"C:\u\key_datas");
        Assert.DoesNotContain(incidents.Frozen, f => f.Pid == other.Id);
    }

    private Process Start(string exe, string arguments)
    {
        var process = Process.Start(new ProcessStartInfo(exe, arguments) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        _started.Add(process);
        return process;
    }

    private static int Child(int parent, string name)
    {
        for (var i = 0; i < 100; i++, Thread.Sleep(50))
        {
            foreach (var (child, of) in Processes.Parents())
            {
                if (of == parent && Path.GetFileNameWithoutExtension(DecoyRule.PathOf(child) ?? "").Equals(name, StringComparison.OrdinalIgnoreCase))
                    return child;
            }
        }

        throw new TimeoutException(name);
    }

    public void Dispose()
    {
        foreach (var process in _started)
        {
            using (process)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }
            }
        }

        _folder.Dispose();
    }
}
