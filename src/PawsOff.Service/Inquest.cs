using PawsOff.Core;
using PawsOff.Ipc;
using PawsOff.Protection;

namespace PawsOff.Service;

/// <summary>Кто завершил стража или службу: записать, а неподписанного приостановить и передать стражу.</summary>
/// <param name="whoKilled">Номер процесса и время, раньше которого он работать не начинал.</param>
/// <param name="isUpdate">Это наш установщик, и заменить программу ему разрешили: зависшую службу он закрывает силой.</param>
/// <param name="holdLimit">Дольше не держим: без стража нет и алерта, отпустить программу было бы некому.</param>
public sealed class Inquest(Func<int, DateTime, Killing?> whoKilled, RemoteGuard guard, SelfJournal self, IReadOnlyList<string> ours,
    Action<string> log, CancellationToken stop, TimeSpan? holdLimit = null, Func<string, bool>? isUpdate = null)
{
    // Дольше страж молчит, только если не поднялся: тогда о завершении говорим без него.
    private static readonly TimeSpan GuardReturns = TimeSpan.FromSeconds(6), Retry = TimeSpan.FromMilliseconds(200);
    private readonly TimeSpan _holdLimit = holdLimit ?? TimeSpan.FromMinutes(2);

    private readonly Lock _gate = new();
    private readonly HashSet<int> _told = [];

    /// <summary>
    /// Связь со стражем пропала. Если его завершили, ждать нового незачем: виновник ещё работает. Если связь просто
    /// оборвалась, записи о завершении этого процесса нет, и мы никого не ищем.
    /// </summary>
    public void GuardLost(int pid, DateTime since)
    {
        Killing? killing;
        lock (_gate)
        {
            killing = whoKilled(pid, since);
            if (killing is null)
                return;
            _told.Add(pid);
        }

        Handle(killing, SelfEventKind.Killed);
    }

    /// <summary>Новый страж сказал, чем кончил прошлый. Обычно мы это уже знаем.</summary>
    public void GuardBroken(SelfEventKind kind, int pid, DateTime since)
    {
        Killing? killing;
        lock (_gate)
        {
            if (_told.Remove(pid))
                return;
            killing = kind == SelfEventKind.Killed ? whoKilled(pid, since) : null;
        }

        log(kind == SelfEventKind.Killed ? "стража закрыли силой" : "страж упал и запустился заново");
        Handle(killing, kind);
    }

    public void ServiceKilled(int pid, DateTime since)
    {
        Killing? killing;
        lock (_gate)
            killing = whoKilled(pid, since);
        Handle(killing, SelfEventKind.Killed);
    }

    // Упавший процесс добивает сама Windows.
    private static bool IsCrash(Killing? killing) => killing is not null
        && killing.By.Path.Equals(Path.Combine(Environment.SystemDirectory, "WerFault.exe"), StringComparison.OrdinalIgnoreCase);

    private void Handle(Killing? killing, SelfEventKind kind)
    {
        if (IsCrash(killing))
            (killing, kind) = (null, SelfEventKind.Crashed);
        if (killing is not null && isUpdate?.Invoke(killing.By.Path) == true)
        {
            log("закрыл установщик, это обновление");
            return;
        }

        using var hold = killing is not null && guard.Settings.FreezeUnsignedPrograms ? KillerHold.Take(killing.Chain, ours) : null;
        if (hold is not null)
            log($"приостановил {hold.Path}, pid {hold.Key.Pid}");
        if (kind == SelfEventKind.Killed)
            log(killing is null ? "кто завершил, неизвестно" : $"завершил {killing.By.Path}, запущен из {killing.By.Parent}, от имени {killing.By.User}");
        var from = Environment.TickCount64;
        // Уведомление говорит, вернулась ли охрана, поэтому даём ей вернуться.
        Wait(from, GuardReturns);
        self.Add(kind, killing?.By);
        if (hold is null)
            return;
        while (Wait(from, _holdLimit))
        {
            var answer = guard.Accuse(hold.Key);
            if (answer.Error == GuardProblem.NoGuard)
                continue;
            log(answer.Success ? "страж принял его, решает человек" : "страж его не взял, отпускаю");
            return;
        }

        log($"страж не вернулся, отпускаю {hold.Path}");
    }

    private bool Wait(long from, TimeSpan limit)
    {
        while (!stop.IsCancellationRequested && Environment.TickCount64 - from < limit.TotalMilliseconds)
        {
            stop.WaitHandle.WaitOne(Retry);
            if (guard.IsConnected)
                return true;
        }

        return false;
    }
}
