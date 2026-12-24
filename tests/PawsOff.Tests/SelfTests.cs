using PawsOff.Core;
using PawsOff.Service;

namespace PawsOff.Tests;

public class SelfTests
{
    [Fact]
    public void Repeated_attacks_become_one_line_and_owner_actions_do_not()
    {
        using var folder = new TempFolder();
        var time = new FakeTime();
        var self = new SelfJournal(new JournalFile<SelfEvent>(folder.File("s.jsonl")), time);
        var sent = new List<SelfEvent>();
        self.Changed += sent.Add;

        for (var i = 0; i < 1000; i++)
            self.Add(SelfEventKind.Killed);
        Assert.Single(sent);
        self.Flush();
        self.Flush();
        Assert.Equal([1, 1000], sent.Select(e => e.Count));

        time.Advance(SelfJournal.MergeWithin.TotalSeconds + 1);
        self.Add(SelfEventKind.Killed);
        self.Add(SelfEventKind.PinChanged);
        self.Add(SelfEventKind.PinChanged);

        var again = new JournalFile<SelfEvent>(folder.File("s.jsonl")).Read();
        Assert.Equal([1000, 1, 1, 1], again.Select(e => e.Count));
    }

    [Fact]
    public void Pause_from_the_previous_run_is_closed_once()
    {
        using var folder = new TempFolder();
        var self = new SelfJournal(new JournalFile<SelfEvent>(folder.File("s.jsonl")));
        self.CloseOldPause();
        self.Add(SelfEventKind.Paused);
        self.CloseOldPause();
        self.CloseOldPause();

        self.Visit(all => Assert.Equal([SelfEventKind.Paused, SelfEventKind.Resumed], all.Select(e => e.Kind)));
    }

    [Fact]
    public void Held_files_cannot_be_deleted_but_keep_working()
    {
        using var folder = new TempFolder();
        var path = folder.File("j.jsonl");
        using (var journal = new Journal(path, hold: true))
        {
            journal.Append(Samples.Event());
            Assert.Throws<IOException>(() => File.Delete(path));
            Assert.Throws<IOException>(() => File.AppendAllText(path, "x"));
            journal.Append(Samples.Event(pid: 101));
            Assert.Equal(2, journal.Read().Count);
        }

        File.Delete(path);
    }

    [Fact]
    public void Access_reports_what_happened_and_survives_saving_while_held()
    {
        using var folder = new TempFolder();
        var path = folder.File("access.json");
        var kinds = new List<SelfEventKind>();
        var access = new AccessGate(path, new FakeTime(), iterations: 1000, hold: true);
        access.Happened += kinds.Add;

        access.ConfirmRecoveryKey(access.SetPin(null, "4071").RecoveryKey!);
        Assert.Throws<IOException>(() => File.Delete(path));
        access.SetPin("4071", "6294");
        access.CheckRecoveryKey("нет");
        access.Check("0000");
        access.Check("0000");
        access.Check("0000");
        access.Check("0000");

        Assert.Equal([SelfEventKind.PinSet, SelfEventKind.PinChanged, SelfEventKind.WrongKey, SelfEventKind.WrongPin,
            SelfEventKind.WrongPin, SelfEventKind.PinLocked], kinds);
        Assert.Equal(PinOutcome.Locked, new AccessGate(path, new FakeTime(), iterations: 1000).Check("6294").Outcome);
        access.Dispose();
    }

    [Fact]
    public void Lock_change_is_reported_once()
    {
        using var folder = new TempFolder();
        using var defense = new SelfDefense("нет такой службы", folder.Path);
        var told = 0;
        defense.LockedChanged = () => told++;

        defense.Locked = false;
        defense.Locked = true;
        defense.Locked = true;
        Assert.Equal(1, told);
    }

    [Fact]
    public void Own_window_denials_stay_out_of_the_journal()
    {
        using var folder = new TempFolder();
        var guard = new DemoGuard();
        using var host = new GuardHost(guard, new Journal(folder.File("j.jsonl"))) { IsOwnWindow = _ => true };
        host.Start();
        guard.Emit();

        Assert.All(host.Events(), e => Assert.True(e.Frozen));
    }
}

public class CrashRecordTests
{
    [Fact]
    public void No_record_for_a_program_that_never_crashed() =>
        Assert.False(CrashRecord.Exists(@"C:\x\pawsoff-no-such.exe", DateTimeOffset.UtcNow.AddDays(-1)));
}
