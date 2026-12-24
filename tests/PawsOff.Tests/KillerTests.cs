using System.Collections.Concurrent;
using System.Diagnostics;
using PawsOff.Core;
using PawsOff.Protection;

namespace PawsOff.Tests;

/// <summary>Кто завершил охрану: заморозка на настоящих процессах.</summary>
public sealed class KillerTests : IDisposable
{
    private readonly TempFolder _folder = new();
    private readonly List<Process> _started = [];

    // Лишний байт в конце ломает подпись, а программа работает как раньше.
    private Process Unsigned()
    {
        var exe = _folder.File(Guid.NewGuid().ToString("N") + ".exe");
        File.WriteAllBytes(exe, [.. File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, "ping.exe")), 0]);
        return Run(exe);
    }

    private Process Signed() => Run(Path.Combine(Environment.SystemDirectory, "ping.exe"));

    private Process Run(string exe)
    {
        var process = Process.Start(new ProcessStartInfo(exe, "-n 60 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        _started.Add(process);
        return process;
    }

    private static bool IsFrozen(Process process)
    {
        process.Refresh();
        return process.Threads.Cast<ProcessThread>().All(t => t.ThreadState == System.Diagnostics.ThreadState.Wait && t.WaitReason == ThreadWaitReason.Suspended);
    }

    private static Suspect Now(Process process) => new(process.Id, DateTime.UtcNow);

    [Fact]
    public void Unsigned_parent_behind_a_signed_tool_is_held()
    {
        Process tool = Signed(), virus = Unsigned();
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
        // Номер достался процессу, который моложе убийства.
        Assert.Null(KillerHold.Take([Now(tool), new(other.Id, DateTime.UtcNow.AddMinutes(-1))], []));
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
            process.Kill();
            process.WaitForExit();
            process.Dispose();
        }

        _folder.Dispose();
    }
}
