using PawsOff.Core;
using PawsOff.Core.Catalog;
using PawsOff.Protection;

namespace PawsOff.Tests;

public sealed class ProgramCodeTests : IDisposable
{
    private static readonly string[] Masks = [@"resources\app.asar", @"resources\*", "*.bin"];
    private static readonly DateTime Started = new(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
    private readonly string _folder = Directory.CreateTempSubdirectory("pawsoff-code").FullName;
    private DateTime? _touched;

    public void Dispose() => Directory.Delete(_folder, true);

    private string Install(string version, string code = "код")
    {
        var home = Path.Combine(_folder, "app-" + version);
        Directory.CreateDirectory(Path.Combine(home, "resources"));
        File.WriteAllText(Path.Combine(home, "resources", "app.asar"), code);
        File.WriteAllText(Path.Combine(home, "snapshot.bin"), "снимок");
        File.WriteAllText(Path.Combine(home, "SquirrelSetup.log"), "журнал");
        return Path.Combine(home, "Wallet.exe");
    }

    private ProgramCode Code => new(Masks, _ => _touched, ["modules"]);

    private static void Passes(ProgramCode.Verdict verdict) => Assert.Equal((null, 0), (verdict.Bad, verdict.Fresh.Count));

    private string Module(string exe, string name, string code = "модуль")
    {
        var home = Path.Combine(Path.GetDirectoryName(exe)!, "modules", name);
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "index.js"), code);
        return home + '\\';
    }

    private ProgramCode.Verdict Check(string exe, string inside, params KnownModule[] known) => Code.Check(exe, Started, known, Version.Parse(inside));

    [Fact]
    public void First_look_is_remembered_and_the_same_code_passes()
    {
        var exe = Install("1.2.0");
        var first = Check(exe, "1.2.0").Fresh.Single();
        Assert.True(first.IsCode);
        Passes(Check(exe, "1.2.0", first));
        // Журнал установщика рядом с программой ничего не решает.
        File.AppendAllText(Path.Combine(_folder, "app-1.2.0", "SquirrelSetup.log"), "ещё");
        Passes(Check(exe, "1.2.0", first));
    }

    [Theory]
    [InlineData(@"resources\app.asar")]
    [InlineData(@"snapshot.bin")]
    [InlineData(@"resources\app\index.js")]
    [InlineData(@"evil.bin")]
    public void Changed_or_added_file_is_refused(string file)
    {
        var exe = Install("1.2.0");
        var known = Code.Look(exe);
        var path = Path.Combine(_folder, "app-1.2.0", file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "чужое");
        var verdict = Check(exe, "1.2.0", known);
        Assert.Empty(verdict.Fresh);
        Assert.Equal(known.Path, verdict.Bad!.Path);
        // Человек признал правку своей.
        Passes(Check(exe, "1.2.0", verdict.Bad));
    }

    [Theory]
    [InlineData("1.10.0", "1.10.0.0", true)]
    // Настоящий, но старый exe в папке с большим номером.
    [InlineData("9.0.0", "1.2.0", false)]
    [InlineData("1.1.0", "1.1.0", false)]
    public void Only_a_really_newer_version_is_accepted(string folder, string inside, bool accepted)
    {
        var known = Code.Look(Install("1.2.0"));
        var verdict = Check(Install(folder, "другой код"), inside, known);
        Assert.Equal((accepted, !accepted), (verdict.Fresh.Count > 0, verdict.Bad is not null));
    }

    [Fact]
    public void Same_code_in_another_place_is_still_the_same()
    {
        var known = Code.Look(Install("1.2.0"));
        Passes(Check(Install("1.1.0"), "1.1.0", known));
    }

    [Fact]
    public void Files_put_back_after_the_start_do_not_help()
    {
        var exe = Install("1.2.0");
        var known = Code.Look(exe);
        _touched = Started.AddMilliseconds(1);
        Assert.Equal("", Check(exe, "1.2.0", known).Bad!.Hash);
        _touched = Started.AddMilliseconds(-1);
        Assert.Null(Check(exe, "1.2.0", known).Bad);
    }

    [Fact]
    public void Missing_or_open_for_writing_code_is_refused_even_the_first_time()
    {
        var exe = Install("1.2.0");
        var main = Path.Combine(_folder, "app-1.2.0", "resources", "app.asar");
        using (new FileStream(main, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            Assert.Equal("", Check(exe, "1.2.0").Bad!.Hash);
        File.Delete(main);
        Directory.CreateDirectory(Path.Combine(_folder, "app-1.2.0", "resources", "app"));
        Assert.Equal("", Check(exe, "1.2.0").Bad!.Hash);
    }

    [Fact]
    public void Remembered_hash_does_not_outlive_a_change()
    {
        var exe = Install("1.2.0");
        var code = Code;
        var before = code.Look(exe);
        Assert.Equal(before, code.Look(exe));
        var main = Path.Combine(_folder, "app-1.2.0", "resources", "app.asar");
        var time = File.GetLastWriteTimeUtc(main);
        File.WriteAllText(main, "дом");
        File.SetLastWriteTimeUtc(main, time);
        Assert.NotEqual(before.Hash, code.Look(exe).Hash);
    }

    [Fact]
    public void Journal_number_grows_when_a_file_is_swapped_and_returned()
    {
        var file = Path.Combine(_folder, "a");
        File.WriteAllText(file, "x");
        long Last()
        {
            using var handle = File.OpenHandle(file);
            return ChangeJournal.Last(handle);
        }

        var before = Last();
        // На этом диске журнала NTFS нет.
        if (before == 0)
            return;
        File.Move(file, file + "2");
        File.Move(file + "2", file);
        Assert.True(Last() > before);
    }

    [Fact]
    public void New_part_is_accepted_and_then_must_not_change()
    {
        var exe = Install("1.2.0");
        var old = Module(exe, "voice-1");
        var known = Code.All(exe);
        Assert.Equal([false, true], known.Select(k => k.IsPart));
        Assert.All(known, k => Assert.True(k.IsCode));
        Passes(Check(exe, "1.2.0", [.. known]));

        // Журнал, который модуль ведёт у себя в папке.
        File.WriteAllText(old + "voice.log", "журнал");
        Passes(Check(exe, "1.2.0", [.. known]));

        var added = Module(exe, "krisp-1");
        var fresh = Check(exe, "1.2.0", [.. known]);
        Assert.Null(fresh.Bad);
        Assert.Equal(added, Assert.Single(fresh.Fresh).Path);
        known = [.. known, .. fresh.Fresh];
        Passes(Check(exe, "1.2.0", [.. known]));

        Module(exe, "voice-1", "чужое");
        var bad = Check(exe, "1.2.0", [.. known]);
        Assert.Equal((old, true, 0), (bad.Bad!.Path, bad.Bad.Hash.Length > 0, bad.Fresh.Count));
        Passes(Check(exe, "1.2.0", [.. known, bad.Bad]));
    }

    [Fact]
    public void Part_downloaded_while_the_program_runs_is_remembered_once_it_settles()
    {
        var exe = Install("1.2.0");
        var known = Code.All(exe);
        Module(exe, "voice-1");
        var start = DateTime.UtcNow.AddMinutes(-5);
        ProgramCode.Verdict Look(DateTime changed, params KnownModule[] more) =>
            new ProgramCode(Masks, f => Name(f).Contains("modules") ? changed : null, ["modules"]).Check(exe, start, [.. known, .. more], Version.Parse("1.2.0"));

        Passes(Look(DateTime.UtcNow));
        var settled = DateTime.UtcNow.AddMinutes(-1);
        var part = Assert.Single(Look(settled).Fresh);
        Passes(Look(settled, part));
        // Меняли после того, как запомнили: даже если вернули как было, до перезапуска не пускаем.
        Assert.Equal("", Look(part.Since!.Value.AddSeconds(1), part).Bad!.Hash);
    }

    private static string Name(Microsoft.Win32.SafeHandles.SafeFileHandle file)
    {
        var name = new System.Text.StringBuilder(1024);
        Native.GetFinalPathNameByHandle(file, name, name.Capacity, 0);
        return name.ToString();
    }

    [Fact]
    public void New_version_brings_its_own_parts()
    {
        var before = Install("1.2.0");
        Module(before, "voice-1");
        var known = Code.All(before);
        var exe = Install("1.3.0", "новый код");
        Module(exe, "voice-1", "новый модуль");
        var verdict = Check(exe, "1.3.0", [.. known]);
        Assert.Null(verdict.Bad);
        Assert.Equal([false, true], verdict.Fresh.Select(f => f.IsPart));
    }

    [Fact]
    public void Part_being_written_is_not_remembered_and_a_link_is_refused()
    {
        var exe = Install("1.2.0");
        var known = Code.All(exe);
        var part = Module(exe, "voice-1");
        using (new FileStream(part + "index.js", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            Passes(Check(exe, "1.2.0", [.. known]));
        var link = Path.Combine(Path.GetDirectoryName(exe)!, "modules", "link-1");
        // Соединение, а не ссылка: на неё прав у обычного человека нет.
        using (var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /j \"{link}\" \"{part.TrimEnd('\\')}\"") { CreateNoWindow = true, UseShellExecute = false })!)
            made.WaitForExit();
        Assert.Equal(new KnownModule(link + '\\', ""), Check(exe, "1.2.0", [.. known]).Bad);
        Directory.Delete(link);
    }

    [Fact]
    public void Catalog_names_the_main_file_first() => Assert.All(ProgramCatalog.Load().Where(e => e.Scripts.Count > 0), e =>
    {
        Assert.DoesNotContain('*', e.Scripts[0]);
        Assert.True(new KnownModule(e.Scripts[0], "").IsCode, e.Id);
        Assert.Equal(e.Scripts, new VaultConfig { Id = e.Id, Name = "", Exe = "", RealPath = "", ViewPath = "", UserSid = "" }.WithRules([e]).Scripts);
    });
}
