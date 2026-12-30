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

    private ProgramCode Code => new(Masks, _ => _touched);

    private ProgramCode.Verdict Check(string exe, string inside, params KnownModule[] known) => Code.Check(exe, Started, known, Version.Parse(inside));

    [Fact]
    public void First_look_is_remembered_and_the_same_code_passes()
    {
        var exe = Install("1.2.0");
        var first = Check(exe, "1.2.0").Fresh!;
        Assert.True(first.IsCode);
        Assert.Equal(new(null, null), Check(exe, "1.2.0", first));
        // Журнал установщика рядом с программой ничего не решает.
        File.AppendAllText(Path.Combine(_folder, "app-1.2.0", "SquirrelSetup.log"), "ещё");
        Assert.Equal(new(null, null), Check(exe, "1.2.0", first));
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
        Assert.Null(verdict.Fresh);
        Assert.Equal(known.Path, verdict.Bad!.Path);
        // Человек признал правку своей.
        Assert.Equal(new(null, null), Check(exe, "1.2.0", verdict.Bad));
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
        Assert.Equal((accepted, !accepted), (verdict.Fresh is not null, verdict.Bad is not null));
    }

    [Fact]
    public void Same_code_in_another_place_is_still_the_same()
    {
        var known = Code.Look(Install("1.2.0"));
        Assert.Equal(new(null, null), Check(Install("1.1.0"), "1.1.0", known));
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
    public void Catalog_names_the_main_file_first() => Assert.All(ProgramCatalog.Load().Where(e => e.Scripts.Count > 0), e =>
    {
        Assert.DoesNotContain('*', e.Scripts[0]);
        Assert.True(new KnownModule(e.Scripts[0], "").IsCode, e.Id);
        Assert.Equal(e.Scripts, new VaultConfig { Id = e.Id, Name = "", Exe = "", RealPath = "", ViewPath = "", UserSid = "" }.WithRules([e]).Scripts);
    });
}
