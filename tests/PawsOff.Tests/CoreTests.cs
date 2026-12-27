using PawsOff.Core;

namespace PawsOff.Tests;

public class AggregatorTests
{
    [Fact]
    public void Many_denials_of_one_process_become_one_event()
    {
        var aggregator = new DenialAggregator();
        var (first, isNew) = aggregator.Add(Samples.Attempt(file: @"C:\a"));
        aggregator.Add(Samples.Attempt(file: @"C:\A", second: 1));
        var (last, again) = aggregator.Add(Samples.Attempt(file: @"C:\b", program: "discord", second: 2));

        Assert.True(isNew);
        Assert.False(again);
        Assert.Equal(first.Id, last.Id);
        Assert.Equal(3, last.Attempts);
        Assert.Equal([@"C:\a", @"C:\b"], last.Files);
        Assert.Equal(["telegram", "discord"], last.ProgramIds);
        Assert.Equal(Samples.Start.AddSeconds(2), last.LastTime);
    }

    [Fact]
    public void Reused_pid_is_another_event()
    {
        var aggregator = new DenialAggregator();
        var first = aggregator.Add(Samples.Attempt(Samples.Process(100, 0))).Event;
        var second = aggregator.Add(Samples.Attempt(Samples.Process(100, 5))).Event;

        Assert.NotEqual(first.Id, second.Id);
    }

    [Fact]
    public void File_list_is_limited_but_attempts_are_counted()
    {
        var aggregator = new DenialAggregator();
        DenialEvent last = null!;
        for (var i = 0; i < DenialAggregator.MaxFiles + 50; i++)
            last = aggregator.Add(Samples.Attempt(file: "f" + i)).Event;

        Assert.Equal(DenialAggregator.MaxFiles, last.Files.Count);
        Assert.Equal(DenialAggregator.MaxFiles + 50, last.Attempts);
    }
}

public class GuardHostTests
{
    [Fact]
    public async Task Publishes_new_event_at_once_and_repeats_in_a_batch()
    {
        using var folder = new TempFolder();
        var guard = new DemoGuard();
        var journal = new Journal(folder.File("j.jsonl"));
        using var host = new GuardHost(guard, journal, flushEvery: TimeSpan.FromHours(1));
        var published = new List<DenialEvent>();
        host.EventChanged += published.Add;
        host.Start();

        guard.Emit();
        Assert.Equal(1, Assert.Single(published).Attempts);
        host.Flush();
        Assert.Equal(4, published[^1].Attempts);
        Assert.Equal(2, published.Count);

        var result = await host.DecideAsync(published[0].Id, UserDecision.ReleaseWithoutAccess);
        Assert.True(result.Success);
        Assert.Equal(UserDecision.ReleaseWithoutAccess, published[^1].Decision);
        Assert.False(published[^1].Frozen);
        Assert.Equal(UserDecision.ReleaseWithoutAccess, Assert.Single(journal.Read()).Decision);

        // Второй раз решать нечего.
        Assert.False((await host.DecideAsync(published[0].Id, UserDecision.Quarantine)).Success);
    }

    [Fact]
    public async Task Events_from_previous_run_cannot_be_decided()
    {
        using var folder = new TempFolder();
        var journal = new Journal(folder.File("j.jsonl"));
        var old = Samples.Event();
        journal.Append(old);
        using var host = new GuardHost(new DemoGuard(), journal);
        host.Start();

        Assert.True(Assert.Single(host.Events()).ProcessGone);
        Assert.False((await host.DecideAsync(old.Id, UserDecision.Quarantine)).Success);
    }

    [Fact]
    public void Process_exit_keeps_the_event()
    {
        using var folder = new TempFolder();
        var guard = new DemoGuard();
        using var host = new GuardHost(guard, new Journal(folder.File("j.jsonl")));
        host.Start();
        var key = guard.Emit();
        guard.Exit(key);

        var entry = Assert.Single(host.Events());
        Assert.True(entry.ProcessGone);
        Assert.True(entry.CanDecide);
    }
}

public class JournalTests
{
    [Fact]
    public void Truncated_last_line_is_skipped_and_next_entry_survives()
    {
        using var folder = new TempFolder();
        var path = folder.File("journal.jsonl");
        var journal = new Journal(path);
        var first = Samples.Event(pid: 1);
        journal.Append(first);
        File.AppendAllText(path, "{\"Id\":\"00000000-0000");

        Assert.Equal(first.Id, Assert.Single(journal.Read()).Id);

        var second = Samples.Event(pid: 2);
        journal.Append(second);
        Assert.Equal(new[] { first.Id, second.Id }.Order(), journal.Read().Select(e => e.Id).Order());
    }

    [Fact]
    public void Later_line_with_same_id_wins_and_garbage_is_ignored()
    {
        using var folder = new TempFolder();
        var path = folder.File("journal.jsonl");
        var journal = new Journal(path);
        var entry = Samples.Event();
        journal.Append(entry);
        File.AppendAllText(path, "мусор\n{}\nnull\n");
        journal.Append(entry with { Decision = UserDecision.Quarantine });

        Assert.Equal(UserDecision.Quarantine, Assert.Single(journal.Read()).Decision);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Full_journal_keeps_the_newest_half_and_the_old_file(bool hold)
    {
        using var folder = new TempFolder();
        var path = folder.File("journal.jsonl");
        const long limit = 20_000;
        var last = Samples.Event();
        using (var journal = new Journal(path, hold, limit))
        {
            for (var i = 0; i < 200; i++)
            {
                last = Samples.Event(pid: i + 1) with { Time = DateTimeOffset.UnixEpoch.AddMinutes(i) };
                journal.Append(last);
                Assert.True(new FileInfo(path).Length <= limit);
            }

            var left = journal.Read();
            Assert.Equal(last.Id, left[^1].Id);
            Assert.InRange(left.Count, 5, 199);
            // Подряд, без дыр: выпало только старое.
            Assert.All(left.Zip(left.Skip(1)), p => Assert.Equal(TimeSpan.FromMinutes(1), p.Second.Time - p.First.Time));
        }

        Assert.True(File.Exists(path + ".old"));
        Assert.False(File.Exists(path + ".tmp"));
        using var again = new Journal(path, hold, limit);
        Assert.Equal(last.Id, again.Read()[^1].Id);
    }

    [Fact]
    public void Journal_that_cannot_be_trimmed_still_takes_events()
    {
        using var folder = new TempFolder();
        var path = folder.File("journal.jsonl");
        Directory.CreateDirectory(path + ".tmp"); // на месте временного файла папка
        using var journal = new Journal(path, hold: true, limit: 2_000);
        for (var i = 0; i < 20; i++)
            journal.Append(Samples.Event(pid: i + 1));
        Assert.Equal(20, journal.Read().Count);
    }

    [Fact]
    public void Window_survives_a_few_failures_but_not_a_stream_of_them()
    {
        using var folder = new TempFolder();
        var (now, log) = (DateTime.UtcNow, folder.File("errors.log"));
        var failures = new PawsOff.App.WindowFailures(() => now);
        for (var i = 0; i < 5; i++)
            Assert.True(failures.Survive(new InvalidOperationException("беда " + i), log));
        Assert.False(failures.Survive(new InvalidOperationException(), log));
        now += TimeSpan.FromMinutes(2);
        Assert.True(failures.Survive(new InvalidOperationException(), log));
        Assert.False(failures.Survive(new OutOfMemoryException(), log));
        Assert.Contains("беда 4", File.ReadAllText(log));
    }

    [Fact]
    public void Broken_settings_give_defaults()
    {
        using var folder = new TempFolder();
        var path = folder.File("app.json");
        File.WriteAllText(path, "{ не json");
        Assert.Equal("auto", SettingsFile.Load<AppSettings>(path).Language);

        SettingsFile.Save(path, new AppSettings { Language = "en" });
        Assert.Equal("en", SettingsFile.Load<AppSettings>(path).Language);
        Assert.Equal("auto", SettingsFile.Load<AppSettings>(path, most: 10).Language);

        File.WriteAllText(path, """{ "Language": null, "Theme": null, "Muted": [ null, { "Path": null }, { "Path": "a", "Publisher": "b" } ] }""");
        var odd = SettingsFile.Load<AppSettings>(path);
        Assert.Equal(("auto", "dark", new MutedProgram("a", "b")), (odd.Language, odd.Theme, Assert.Single(odd.Muted)));
        File.WriteAllText(path, """{ "Muted": null }""");
        Assert.Empty(SettingsFile.Load<AppSettings>(path).Muted);
    }
}

public class RedactorTests
{
    [Theory]
    [InlineData(@"C:\Users\Ivan Petrov\Downloads\a.exe", @"C:\Users\***\Downloads\a.exe")]
    [InlineData(@"c:\users\DEMOUS~1\x", @"c:\users\***\x")]
    [InlineData(@"\\?\C:\Users\kate\x and D:/Users/bob/y", @"\\?\C:\Users\***\x and D:/Users/***/y")]
    [InlineData(@"C:\Users\Public\tool.exe", @"C:\Users\Public\tool.exe")]
    public void Profile_folder_is_masked(string input, string expected) =>
        Assert.Equal(expected, Redactor.Redact(input));

    [Fact]
    public void Names_are_masked_as_whole_words_only()
    {
        var text = Redactor.Redact("kate on KATE-PC, D:\\kate\\x, skater", "Kate", "KATE-PC", "k");

        Assert.Equal("*** on ***-PC, D:\\***\\x, skater", text);
    }
}

public class TheftSignsTests
{
    private static readonly DenialEvent Quiet = Samples.Event() with
    {
        Process = new ProcessInfo(1, Samples.Start, @"C:\Program Files\Sync\sync.exe", "Sync Ltd."),
        FirstSeen = Samples.Start.AddDays(-90),
        Files = [@"C:\data\settingss"],
        Ancestry = [],
    };

    [Fact]
    public void Old_signed_program_has_no_signs() => Assert.Equal(TheftSigns.None, TheftSignsReader.Read(Quiet));

    [Fact]
    public void Each_sign_is_read_on_its_own()
    {
        Assert.Equal(TheftSigns.Unsigned, TheftSignsReader.Read(Quiet with { Process = Quiet.Process with { Publisher = null } }));
        Assert.Equal(TheftSigns.JustAppeared, TheftSignsReader.Read(Quiet with { FirstSeen = Quiet.Time.AddMinutes(-2) }));
        Assert.Equal(TheftSigns.FromDownloads, TheftSignsReader.Read(
            Quiet with { Process = Quiet.Process with { ImagePath = @"C:\Users\demo\AppData\Local\Temp\a\b.exe" } }));
        Assert.Equal(TheftSigns.LoginKey, TheftSignsReader.Read(Quiet with { Files = [@"C:\tdata\key_datas"] }));
        Assert.Equal(TheftSigns.Script, TheftSignsReader.Read(
            Quiet with { Ancestry = [new ProcessInfo(2, Samples.Start, @"C:\Windows\System32\cmd.exe", "Microsoft Windows")] }));
    }

    [Fact]
    public void Folder_name_must_match_whole()
    {
        Assert.Null(TheftSignsReader.DropFolder(@"C:\Temperature\MyDownloads\a.exe"));
        var path = @"C:\Users\demo\downloads\a.exe";
        Assert.Equal("downloads", path[TheftSignsReader.DropFolder(path)!.Value]);
    }
}
