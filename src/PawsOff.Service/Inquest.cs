using PawsOff.Core;
using PawsOff.Ipc;
using PawsOff.Protection;

namespace PawsOff.Service;

/// <summary>Кто завершил стража или службу: записать, а неподписанного приостановить и передать стражу.</summary>
public sealed class Inquest(KillTrace kills, RemoteGuard guard, SelfJournal self, IReadOnlyList<string> ours, Action<string> log, CancellationToken stop)
{
    // Дольше страж молчит, только если не поднялся: тогда о завершении говорим без него.
    private static readonly TimeSpan GuardReturns = TimeSpan.FromSeconds(6), Retry = TimeSpan.FromMilliseconds(200);

    private readonly Lock _gate = new();
    private int _told;

    /// <summary>Связь со стражем пропала. Если его завершили, ждать нового незачем: виновник ещё работает.</summary>
    public void GuardLost(int pid)
    {
        Killing? killing;
        lock (_gate)
        {
            killing = kills.WhoKilled(pid);
            if (killing is null)
                return;
            _told = pid;
        }

        Handle(killing);
    }

    /// <summary>Новый страж сказал, что прошлого завершили. Обычно мы это уже знаем.</summary>
    public void GuardKilled(int pid)
    {
        Killing? killing;
        lock (_gate)
        {
            if (_told == pid)
            {
                _told = 0;
                return;
            }

            killing = kills.WhoKilled(pid);
        }

        log("стража закрыли силой");
        Handle(killing);
    }

    public void ServiceKilled(int pid)
    {
        Killing? killing;
        lock (_gate)
            killing = kills.WhoKilled(pid);
        Handle(killing);
    }

    private void Handle(Killing? killing)
    {
        using var hold = killing is not null && guard.Settings.FreezeUnsignedPrograms ? KillerHold.Take(killing.Chain, ours) : null;
        if (hold is not null)
            log($"приостановил {hold.Path}, pid {hold.Key.Pid}");
        log(killing is null ? "кто завершил, неизвестно" : $"завершил {killing.By.Path}, запущен из {killing.By.Parent}, от имени {killing.By.User}");
        // Уведомление говорит, вернулась ли охрана, поэтому даём ей вернуться.
        Wait(GuardReturns);
        self.Add(SelfEventKind.Killed, killing?.By);
        if (hold is null)
            return;
        while (Wait(Timeout.InfiniteTimeSpan))
        {
            var answer = guard.Accuse(hold.Key);
            if (answer.Error == GuardProblem.NoGuard)
                continue;
            log(answer.Success ? "страж принял его, решает человек" : "страж его не взял, отпускаю");
            return;
        }
    }

    private bool Wait(TimeSpan limit)
    {
        var from = Environment.TickCount64;
        while (!stop.IsCancellationRequested && (limit == Timeout.InfiniteTimeSpan || Environment.TickCount64 - from < limit.TotalMilliseconds))
        {
            stop.WaitHandle.WaitOne(Retry);
            if (guard.IsConnected)
                return true;
        }

        return false;
    }
}
