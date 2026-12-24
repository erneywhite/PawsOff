using PawsOff.Core;
using PawsOff.Ipc;
using PawsOff.Protection;
using PawsOff.Service;

Console.OutputEncoding = System.Text.Encoding.UTF8;
if (args is ["--recover"])
    return await RecoveryCommand.RunAsync("PawsOff");

if (args is ["--scan", ..])
    return ScanCommand.Run(args.Contains("--disks"));

var options = ServiceOptions.Parse(args);
if (options.Error is not null)
{
    Console.Error.WriteLine(options.Error);
    return 2;
}

if (!options.Console)
{
    using var defense = new SelfDefense("PawsOff", AppContext.BaseDirectory);
    var ran = WindowsService.Run("PawsOff", (arguments, ct) => GuardAsync(options, arguments, defense, ct), defense);
    if (!ran)
        Console.Error.WriteLine("Запуск не из диспетчера служб. Для отладки: PawsOff.Service --console");
    return ran ? 0 : 1;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};

var demo = new DemoGuard(options.DemoInterval);
Console.WriteLine($"Канал: {options.PipeName}. Данные: {options.DataDirectory}.");
Console.WriteLine($"Пускаю приложение: {options.AppPath}");
Console.WriteLine("Команды: e — событие, x — последний процесс завершился, q — выход.");
var server = RunAsync(demo, options, stop.Token);

var commands = new Thread(() =>
{
    ProcessKey? last = null;
    while (Console.ReadLine() is { } line)
    {
        switch (line.Trim())
        {
            case "e":
                last = demo.Emit();
                break;
            case "x" when last is { } key:
                demo.Exit(key);
                break;
            case "q":
                stop.Cancel();
                return;
        }
    }
})
{ IsBackground = true };
commands.Start();

await server;
return 0;

static async Task GuardAsync(ServiceOptions options, string[] arguments, SelfDefense defense, CancellationToken ct)
{
    // Охрана должна подняться раньше программ из автозапуска.
    System.Diagnostics.Process.GetCurrentProcess().PriorityClass = System.Diagnostics.ProcessPriorityClass.High;
    SystemFolders.EnsurePrivate(options.DataDirectory);
    var log = new ServiceLog(Path.Combine(options.DataDirectory, "service.log"));
    try
    {
        log.Write("служба стартует");
        defense.Log = log.Write;
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            RunMarker.Crash();
            log.Write("служба падает: " + e.ExceptionObject);
        };
        try
        {
            ServiceRecovery.Ensure("PawsOff");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            log.Write("автоперезапуск не настроен: " + ex.Message);
        }

        var configPath = Path.Combine(options.DataDirectory, "guard.json");
        var config = GuardConfig.Load(configPath);
        using var access = new AccessGate(Path.Combine(options.DataDirectory, "access.json"), hold: true);
        // Раньше всего долгого: до этой строки службу можно остановить.
        defense.Locked = access.State.HasRecoveryKey;
        defense.Hold([configPath]);
        using var selfFile = new JournalFile<SelfEvent>(Path.Combine(options.DataDirectory, "self.jsonl"), hold: true);
        var self = new SelfJournal(selfFile);
        self.Faulted += ex => log.Write("Журнал сторожа не записан: " + ex.Message);
        var guard = new WinFspGuard(config, options.DataDirectory, options.MountDirectory, log.Write, changed =>
        {
            // Мы сами держим файл открытым, чтобы его не подменили; на миг записи отпускаем.
            defense.Release(configPath);
            try
            {
                changed.Save(configPath);
            }
            finally
            {
                defense.Hold([configPath]);
            }
        });
        var recovery = new RecoveryServer(access, () =>
        {
            self.Add(SelfEventKind.Emergency);
            defense.Release(configPath);
            defense.Locked = false;
            defense.Apply();
            return [.. Dismantle(guard, configPath), .. StopForGood()];
        }, log.Write);
        if (arguments.Contains(ServiceRecovery.RecoverArgument))
        {
            log.Write("охрана не включается: ждём ключ восстановления");
            using (guard)
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                limit.CancelAfter(TimeSpan.FromMinutes(5));
                // Выход с ошибкой: Windows поднимет службу заново, уже с охраной.
                if (!await recovery.RunAsync(limit.Token) && !ct.IsCancellationRequested)
                    throw new TimeoutException("ключ не ввели, возвращаюсь к обычной работе");
            }

            return;
        }

        using var kills = new KillTrace(Path.Combine(options.DataDirectory, "kills.etl"), log.Write);
        var (previous, previousPid) = RunMarker.Set(Environment.ProcessPath!);
        if (previous != PreviousRun.Finished)
        {
            log.Write(previous == PreviousRun.Crashed ? "прошлый раз служба упала" : "прошлый раз службу закрыли силой");
            if (previous == PreviousRun.Crashed)
                self.Add(SelfEventKind.Crashed);
        }

        // В стороне: охрана не должна ждать чтения записи.
        var traced = Task.Run(() =>
        {
            if (previous == PreviousRun.Killed)
                self.Add(SelfEventKind.Killed, Named(kills.WhoKilled(previousPid)));
            else
                kills.Start();
        }, CancellationToken.None);

        Culprit? Named(Culprit? by)
        {
            log.Write(by is null ? "кто завершил, неизвестно" : $"завершил {by.Path}, запущен из {by.Parent}, от имени {by.User}");
            return by;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var recovered = false;
        var emergency = Task.Run(async () =>
        {
            if (!await recovery.RunAsync(stop.Token))
                return;
            recovered = true;
            stop.Cancel();
        }, CancellationToken.None);
        await RunAsync(guard, options, stop.Token, log.Write, access, () => recovered, self, defense,
            pid => Named(kills.WhoKilled(pid)));
        stop.Cancel();
        await emergency;
        await traced;
        RunMarker.Clear();
        log.Write("служба остановлена");
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        log.Write(ex.ToString());
        RunMarker.Crash();
        throw;
    }
}

// Что вернулось на место, из настроек убираем, прежний файл остаётся рядом. Что не вернулось, остаётся
// в настройках: команду можно повторить.
static IReadOnlyList<string> Dismantle(WinFspGuard guard, string configPath)
{
    var config = guard.Config;
    var problems = guard.Dismantle();
    try
    {
        if (File.Exists(configPath))
            File.Copy(configPath, $"{configPath}.{DateTime.Now:yyyyMMdd-HHmmss}");
        (config with { Vaults = [.. config.Vaults.Where(v => problems.ContainsKey(v.Id))] }).Save(configPath);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        return [.. problems.Values, "Настройки охраны не записались: " + ex.Message];
    }

    return [.. problems.Values];
}

static IEnumerable<string> StopForGood()
{
    try
    {
        ServiceRecovery.DisableAutostart("PawsOff");
        return [];
    }
    catch (System.ComponentModel.Win32Exception ex)
    {
        return ["Автозапуск службы не выключился: " + ex.Message];
    }
}

static async Task RunAsync(
    IGuard guard, ServiceOptions options, CancellationToken ct, Action<string>? log = null,
    AccessGate? access = null, Func<bool>? closeWindows = null,
    SelfJournal? self = null, SelfDefense? defense = null, Func<int, Culprit?>? whoKilled = null)
{
    log ??= Console.WriteLine;
    using var journal = new Journal(Path.Combine(options.DataDirectory, "journal.jsonl"), hold: !options.Console);
    access ??= new AccessGate(Path.Combine(options.DataDirectory, "access.json"));
    using var host = new GuardHost(guard, journal, access: access, self: self)
    {
        Registry = new ProgramRegistry(guard, Path.Combine(options.DataDirectory, "choices.json"),
            sid => UserScan.Run(sid, guard as WinFspGuard, log), guard is WinFspGuard real ? () => real.Places : null, recognize: UserScan.Recognize,
            hasData: guard is WinFspGuard vaults ? vaults.HasFiles : null),
    };
    host.Faulted += ex => log("Журнал не записан: " + ex.Message);
    host.EventChanged += e => log(
        $"{e.Time:HH:mm:ss} {e.Process.ImagePath} (pid {e.Process.Pid}), попыток {e.Attempts}, {e.Decision}");
    // «Запущена» докладываем после включения охраны: вход в Windows не должен её обогнать. Но зависшая
    // охрана не должна и запереть компьютер, поэтому ждём не дольше 15 секунд: данные при этом закрыты.
    var started = Task.Run(host.Start, CancellationToken.None);
    if (started.Wait(TimeSpan.FromSeconds(15), CancellationToken.None))
        await started;
    else
        log("охрана поднимается дольше 15 секунд");
    // В консольном режиме окно запускает разработчик, служба за ним не следит.
    using var keeper = options.Console ? null : new AppKeeper(
        options.AppPath, log, host.Resume, (crashed, pid) => ThreadPool.QueueUserWorkItem(_ =>
        {
            if (crashed)
                self?.Add(SelfEventKind.WindowCrashed);
            else
                self?.Add(SelfEventKind.WindowKilled, whoKilled?.Invoke(pid));
        }));
    if (keeper is not null)
    {
        host.PausedChanged += keeper.SetPaused;
        host.IsOwnWindow = keeper.OwnsQuick;
    }

    if (defense is not null)
    {
        var paused = false;
        void Refresh()
        {
            defense.Locked = access.State.HasRecoveryKey && !paused;
            // Права на сотни файлов меняются не мгновенно, а ответа на PIN ждёт человек.
            ThreadPool.QueueUserWorkItem(_ => defense.Apply());
        }

        host.PausedChanged += value =>
        {
            paused = value;
            Refresh();
        };
        access.Happened += kind =>
        {
            if (kind is SelfEventKind.PinSet or SelfEventKind.KeyChanged)
                Refresh();
        };
        Refresh();
        ThreadPool.QueueUserWorkItem(_ => defense.HoldProgram());
    }

    using var recheck = guard is WinFspGuard own ? new Recheck(() => Recheck.Look(own.Exes), () =>
    {
        foreach (var user in own.Owners)
            host.Registry.Check(user.Key, [.. user]);
    }, log) : null;
    if (recheck is not null)
        host.PausedChanged += value => recheck.Paused = value;
    recheck?.Start();

    var server = new PipeServer(
        host, new ExePathClientVerifier(options.AppPath, keeper is null ? null : keeper.Owns), options.PipeName, log);
    keeper?.Start();
    await server.RunAsync(ct);
    if (closeWindows?.Invoke() == true)
        keeper?.CloseWindows();
}
