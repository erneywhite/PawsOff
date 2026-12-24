using System.Collections.Concurrent;
using System.Diagnostics;
using PawsOff.Core;
using PawsOff.Ipc;
using PawsOff.Protection;

namespace PawsOff.Tests;

/// <summary>Кто завершил охрану: заморозка на настоящих процессах.</summary>
public sealed class KillerTests : IDisposable
{
    private readonly TempFolder _folder = new();
    private readonly List<Process> _started = [];

    // Лишний байт в конце ломает подпись, а программа работает как раньше.
    internal Process Unsigned()
    {
        var exe = _folder.File(Guid.NewGuid().ToString("N") + ".exe");
        File.WriteAllBytes(exe, [.. File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, "ping.exe")), 0]);
        return Run(exe);
    }

    private Process Signed() => Run(Path.Combine(Environment.SystemDirectory, "ping.exe"));

    // taskkill к этому времени уже вышел, а cmd ещё работает.
    private Process Hand() => Run(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c ping -n 60 127.0.0.1");

    private Process Run(string exe, string arguments = "-n 60 127.0.0.1")
    {
        var process = Process.Start(new ProcessStartInfo(exe, arguments) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        _started.Add(process);
        return process;
    }

    internal static bool IsFrozen(Process process)
    {
        process.Refresh();
        return process.Threads.Cast<ProcessThread>().All(t => t.ThreadState == System.Diagnostics.ThreadState.Wait && t.WaitReason == ThreadWaitReason.Suspended);
    }

    internal static Suspect Now(Process process) => new(process.Id, DateTime.UtcNow);

    [Fact]
    public void Unsigned_parent_behind_a_signed_tool_is_held()
    {
        Process tool = Hand(), virus = Unsigned();
        Thread.Sleep(300);
        using (var hold = KillerHold.Take([Now(tool), Now(virus)], []))
        {
            Assert.Equal(virus.Id, hold!.Key.Pid);
            Assert.True(IsFrozen(virus));
            Assert.False(IsFrozen(tool));
        }

        Assert.False(IsFrozen(virus));
    }

    [Fact]
    public void Nobody_is_held_by_mistake()
    {
        Process tool = Signed(), other = Unsigned();
        Thread.Sleep(300);
        // Номер достался процессу, который моложе убийства.
        Assert.Null(KillerHold.Take([Now(tool), new(other.Id, DateTime.UtcNow.AddMinutes(-1))], []));
        // Обычная подписанная программа: кто её запустил, ни при чём.
        Assert.Null(KillerHold.Take([Now(tool), Now(other)], []));
        // taskkill уже вышел, но мы знаем, что это был он.
        using (var hold = KillerHold.Take([new(999_999, DateTime.UtcNow, Path.Combine(Environment.SystemDirectory, "taskkill.exe")), Now(other)], []))
            Assert.Equal(other.Id, hold!.Key.Pid);
        // Наш собственный exe.
        Assert.Null(KillerHold.Take([Now(other)], [other.MainModule!.FileName]));
        Assert.False(IsFrozen(other));
    }

    [Fact]
    public void Guard_takes_over_so_the_killer_never_wakes_up_and_can_be_released()
    {
        Process virus = Unsigned(), tool = Signed();
        Thread.Sleep(300);
        using var incidents = new Incidents(new GuardSettings(), new FirstSeen(_folder.File("seen.txt")), _folder.File("q"));
        using var denied = new BlockingCollection<DenialAttempt>();
        incidents.Denied += denied.Add;
        var hold = KillerHold.Take([Now(virus)], [])!;
        Assert.True(incidents.Accuse(hold.Key, "guard.exe"));
        hold.Dispose();
        Assert.True(IsFrozen(virus));
        Assert.True(denied.TryTake(out var attempt, 5000));
        Assert.Equal((DenialReason.KilledGuard, true, DenialAttempt.GuardItself), (attempt.Reason, attempt.Frozen, attempt.ProgramId));

        Assert.True(incidents.Apply(hold.Key, UserDecision.ReleaseWithoutAccess).Success);
        Assert.False(IsFrozen(virus));
        // Отпустили, а он снова за своё.
        Assert.True(incidents.Accuse(hold.Key, "guard.exe"));
        Assert.True(IsFrozen(virus));

        Assert.False(incidents.Accuse(hold.Key with { StartTime = hold.Key.StartTime.AddSeconds(-1) }, "guard.exe"));
        Assert.False(incidents.Accuse(new(tool.Id, tool.StartTime), "guard.exe"));
        Assert.False(IsFrozen(tool));
    }

    [Fact]
    public void Guard_never_freezes_itself_or_ours()
    {
        Assert.Empty(Incidents.Freeze(Environment.ProcessId, []));
        var ours = Unsigned();
        Thread.Sleep(300);
        Assert.Empty(Incidents.Freeze(ours.Id, [ours.MainModule!.FileName]));
        using var incidents = new Incidents(new GuardSettings(), new FirstSeen(_folder.File("seen.txt")), _folder.File("q"), [ours.MainModule!.FileName]);
        Assert.False(incidents.Accuse(new(ours.Id, ProcessClock.Of(ours.Id)!.Value), "guard.exe"));
        Assert.False(IsFrozen(ours));
    }

    [Fact]
    public void Next_guard_can_release_what_the_previous_one_froze()
    {
        var virus = Unsigned();
        Thread.Sleep(300);
        var key = new ProcessKey(virus.Id, ProcessClock.Of(virus.Id)!.Value);
        Incidents Guard() => new(new GuardSettings(), new FirstSeen(_folder.File("seen.txt")), _folder.File("q"), [], _folder.File("frozen.json"));
        using (var killed = Guard())
            Assert.True(killed.Accuse(key, "guard.exe"));

        using var next = Guard();
        using var denied = new BlockingCollection<DenialAttempt>();
        next.Denied += denied.Add;
        next.Adopt();
        Assert.Equal([key], next.Frozen);
        Assert.True(denied.TryTake(out var attempt, 5000));
        Assert.Equal((DenialReason.KilledGuard, true, key), (attempt.Reason, attempt.Frozen, attempt.Process.Key));
        Assert.True(IsFrozen(virus));
        Assert.True(next.Apply(key, UserDecision.ReleaseWithoutAccess).Success);
        Assert.False(IsFrozen(virus));
        using var third = Guard();
        third.Adopt();
        Assert.Empty(third.Frozen);
    }

    [Fact]
    public void Stranger_is_frozen_before_the_answer_and_a_signed_one_goes_on()
    {
        Process virus = Unsigned(), tool = Signed();
        Thread.Sleep(300);
        using var incidents = new Incidents(new GuardSettings(), new FirstSeen(_folder.File("seen.txt")), _folder.File("q"));
        using var denied = new BlockingCollection<DenialAttempt>();
        using var exited = new BlockingCollection<ProcessKey>();
        incidents.Denied += denied.Add;
        incidents.Exited += exited.Add;
        incidents.Report(virus.Id, new Rejection(DenialReason.OtherProgram), "telegram", "a");
        Assert.True(IsFrozen(virus));
        incidents.Report(virus.Id, new Rejection(DenialReason.OtherProgram), "telegram", "b");
        Assert.True(denied.TryTake(out var a, 5000) && denied.TryTake(out var b, 5000) && a.FilePath == "a" && b.FilePath == "b" && a.Frozen && b.Frozen);
        incidents.Report(tool.Id, new Rejection(DenialReason.OtherProgram), "telegram", "c");
        Assert.True(denied.TryTake(out var c, 5000) && !c.Frozen);
        Assert.False(IsFrozen(tool));
        virus.Kill();
        Assert.True(exited.TryTake(out var gone, 5000));
        Assert.Equal(virus.Id, gone.Pid);
    }

    [Fact]
    public void Module_inside_a_guarded_folder_is_read_from_the_vault()
    {
        var system = Path.Combine(Environment.SystemDirectory, "ping.exe");
        File.WriteAllBytes(_folder.File("plain.dll"), [.. File.ReadAllBytes(system), 0]);
        ModuleCheck.Volumes["test"] = new(@"\Device\PawsTest", _folder.Path, @"C:\u\Profile");
        try
        {
            Assert.Equal(@"C:\u\Profile\plain.dll", ModuleCheck.Suspicious(@"\Device\PawsTest\plain.dll", Environment.ProcessId, new([], [])));
            Assert.NotNull(ModuleCheck.Suspicious(@"\Device\PawsTestOther\plain.dll", Environment.ProcessId, new([], [])));
        }
        finally
        {
            ModuleCheck.Volumes.TryRemove("test", out _);
        }
    }

    [Fact]
    public void Killing_the_guard_after_a_release_asks_the_person_again()
    {
        var aggregator = new DenialAggregator();
        var first = aggregator.Add(Samples.Attempt()).Event;
        aggregator.Replace(first with { Decision = UserDecision.ReleaseWithoutAccess, Frozen = false });
        var kill = Samples.Attempt(program: DenialAttempt.GuardItself, second: 5) with { Reason = DenialReason.KilledGuard };
        var (second, isNew) = aggregator.Add(kill);
        Assert.True(isNew);
        Assert.True(second.NeedsAlert);
        Assert.NotEqual(first.Id, second.Id);
        // Повтор после переподключения службы новым случаем не считаем.
        Assert.False(aggregator.Add(kill).IsNew);
    }

    public void Dispose()
    {
        foreach (var process in _started)
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            process.Dispose();
        }

        _folder.Dispose();
    }
}
