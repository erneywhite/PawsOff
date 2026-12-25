using PawsOff.Core;
using PawsOff.Hosting;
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
    public void Different_culprits_stay_apart_and_survive_the_file()
    {
        using var folder = new TempFolder();
        var self = new SelfJournal(new JournalFile<SelfEvent>(folder.File("s.jsonl")), new FakeTime());
        var by = new Culprit(@"C:\Windows\System32\taskkill.exe", @"C:\Windows\System32\cmd.exe", "User");
        self.Add(SelfEventKind.Killed, by);
        self.Add(SelfEventKind.Killed, by with { });
        self.Add(SelfEventKind.Killed);
        self.Flush();

        var again = new JournalFile<SelfEvent>(folder.File("s.jsonl")).Read();
        Assert.Equal([(2, by), (1, null)], again.Select(e => (e.Count, e.By)));
    }

    [Fact]
    public void Killer_is_found_with_its_parent_even_if_the_number_was_used_before()
    {
        var at = new DateTime(2026, 12, 24, 3, 0, 0, DateTimeKind.Utc);
        KillTrace.Entry Start(int second, int pid, int parent, string path) => new(false, pid, parent, at.AddSeconds(second), path, null);
        KillTrace.Entry Kill(int second, int target, int actor) => new(true, target, actor, at.AddSeconds(second), null, "User");
        List<KillTrace.Entry> entries =
        [
            Start(1, 20, 1, "old.exe"), Start(2, 10, 1, "cmd.exe"), Start(3, 20, 10, "taskkill.exe"),
            Kill(4, 500, 20), Kill(5, 500, 500), Start(6, 20, 1, "later.exe"), Kill(7, 600, 30), Kill(8, 700, 40),
        ];
        (string, int)? Running(int pid, DateTime before) => pid == 30 ? ("Taskmgr.exe", 50) : null;

        Assert.Equal(new Culprit("taskkill.exe", "cmd.exe", "User"), KillTrace.Find(entries, 500, at, Running)!.By);
        Assert.Equal([new(20, at.AddSeconds(4), "taskkill.exe"), new(10, at.AddSeconds(3), "cmd.exe")], KillTrace.Find(entries, 500, at, Running)!.Chain);
        Assert.Equal(new Culprit("Taskmgr.exe", null, "User"), KillTrace.Find(entries, 600, at, Running)!.By);
        Assert.Equal([30, 50], KillTrace.Find(entries, 600, at, Running)!.Chain.Select(s => s.Pid));
        Assert.Null(KillTrace.Find(entries, 700, at, Running));
        Assert.Null(KillTrace.Find(entries, 1, at, Running));
        // Номер раньше был у другого процесса, его и завершили.
        Assert.Null(KillTrace.Find(entries, 500, at.AddSeconds(4.5), Running));
    }

    [Fact]
    public void Same_line_cannot_push_everything_out_of_the_log()
    {
        using var folder = new TempFolder();
        using (var log = new PawsOff.Hosting.ServiceLog(folder.File("s.log")))
        {
            log.Write("ТРЕВОГА");
            for (var i = 0; i < 10; i++)
                log.Write("ТРЕВОГА ещё раз");
            for (var i = 0; i < 10_000; i++)
                log.Write("Отклонено подключение к каналу.");
            log.Write("дальше");
        }

        var lines = File.ReadAllLines(folder.File("s.log"));
        // Тревоги все, повторы пять раз и строка о том, сколько их было.
        Assert.Equal(18, lines.Length);
        Assert.EndsWith("ТРЕВОГА", lines[0]);
        Assert.EndsWith("дальше", lines[^2]);
        Assert.EndsWith("(и ещё 9995 раз)", lines[^1]);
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

    [Theory]
    [InlineData("D:AI(A;OICIID;FA;;;SY)(A;OICIID;FA;;;BA)(A;OICIID;0x1200a9;;;BU)", true)]
    // Унаследовано от папки, которую ещё не открыли.
    [InlineData("D:AI(A;OICIID;0x1200a9;;;OW)(A;OICIID;FA;;;SY)(A;OICIID;0x1200a9;;;BA)", false)]
    [InlineData("D:P(A;OICI;FA;;;SY)(A;OICI;0x1200a9;;;BA)(A;OICI;0x1200a9;;;OW)", false)]
    public void Folder_that_inherited_the_lock_is_not_open(string sddl, bool open)
    {
        var rights = new System.Security.AccessControl.DirectorySecurity();
        rights.SetSecurityDescriptorSddlForm(sddl);
        Assert.Equal(open, SelfDefense.IsOpen(rights));
    }

    [System.Runtime.InteropServices.DllImport("advapi32", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool SetFileSecurityW(string path, uint what, byte[] rights);

    // Служба открывает общую папку позже стража, и на его папку это само не переходит.
    [Fact]
    public async Task Inner_folder_opens_even_when_the_outer_one_is_late()
    {
        using var folder = new TempFolder();
        var outer = new DirectoryInfo(folder.File("outer"));
        outer.Create();
        var inner = outer.CreateSubdirectory("inner");
        var rights = new System.Security.AccessControl.DirectorySecurity();
        rights.SetSecurityDescriptorSddlForm("D:P(A;OICI;FA;;;WD)(A;OICI;FA;;;OW)", System.Security.AccessControl.AccessControlSections.Access);
        outer.SetAccessControl(rights);
        Assert.False(SelfDefense.IsOpen(inner.GetAccessControl()));

        var opening = Task.Run(() => SelfDefense.Open(inner));
        await Task.Delay(400);
        Assert.False(opening.IsCompleted);
        rights.SetSecurityDescriptorSddlForm("D:(A;OICI;FA;;;WD)", System.Security.AccessControl.AccessControlSections.Access);
        Assert.True(SetFileSecurityW(outer.FullName, 4, rights.GetSecurityDescriptorBinaryForm()));
        await opening;
        Assert.True(SelfDefense.IsOpen(inner.GetAccessControl()));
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
