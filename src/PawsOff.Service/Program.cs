using PawsOff.Core;
using PawsOff.Hosting;
using PawsOff.Ipc;
using PawsOff.Protection;
using PawsOff.Service;

Console.OutputEncoding = System.Text.Encoding.UTF8;
if (args is ["--recover"])
    return await RecoveryCommand.RunAsync(ServiceNames.Guard);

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
    using var defense = new SelfDefense(ServiceNames.Main, AppContext.BaseDirectory);
    var ran = WindowsService.Run(ServiceNames.Main, (_, ct) => ServeAsync(options, defense, ct), defense);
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

// Папки, PIN и заморозка живут в отдельном процессе, у стража. Здесь журнал, поиск программ и окно: упади мы,
// программы под охраной этого не заметят.
static async Task ServeAsync(ServiceOptions options, SelfDefense defense, CancellationToken ct)
{
    SystemFolders.EnsurePrivate(options.DataDirectory);
    var log = new ServiceLog(Path.Combine(options.DataDirectory, "service.log"));
    var marker = new RunMarker("Running");
    try
    {
        log.Write("служба стартует");
        defense.Log = log.Write;
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            marker.Crash();
            log.Write("служба падает: " + e.ExceptionObject);
        };
        try
        {
            ServiceRecovery.Ensure(ServiceNames.Main);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            log.Write("автоперезапуск не настроен: " + ex.Message);
        }

        using var selfFile = new JournalFile<SelfEvent>(Path.Combine(options.DataDirectory, "self.jsonl"), hold: true);
        var self = new SelfJournal(selfFile);
        self.Faulted += ex => log.Write("Журнал сторожа не записан: " + ex.Message);
        using var kills = new KillTrace(Path.Combine(options.DataDirectory, "kills.etl"), log.Write);
        var (previous, previousPid, previousSince) = marker.Set(Environment.ProcessPath!);
        if (previous != PreviousRun.Finished)
        {
            log.Write(previous == PreviousRun.Crashed ? "прошлый раз служба упала" : "прошлый раз службу закрыли силой");
            if (previous == PreviousRun.Crashed)
                self.Add(SelfEventKind.Crashed);
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ended = false;
        void End()
        {
            log.Write("аварийный выход: останавливаюсь");
            defense.Locked = false;
            defense.Apply();
            ended = true;
            stop.Cancel();
        }

        var guard = new RemoteGuard(log: log.Write, missing: () =>
        {
            // Страж, запущенный аварийной командой, канал к нам не открывает и об уходе не скажет.
            if (!ended && !ServiceRecovery.StartsItself(ServiceNames.Guard) && !ServiceRecovery.StartsItself(ServiceNames.Main))
                End();
            else if (ServiceRecovery.StartIfStopped(ServiceNames.Guard))
                log.Write("страж не работал, запускаю");
        });
        // Разрешение даёт страж после PIN или ключа, подделать файл может только SYSTEM. Смотрим и на старте: дознание идёт
        // секунды, и установщик успел бы закончить.
        var permit = new UpdatePermit(Path.Combine(options.DataDirectory, "update.txt"));
        var (updating, started) = (permit.Left > TimeSpan.Zero, Environment.TickCount64);
        var setup = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory) + @".Setup\PawsOff.App.exe";
        bool IsUpdate(string path) => path.Equals(setup, StringComparison.OrdinalIgnoreCase)
            && (updating && Environment.TickCount64 - started < 60_000 || permit.Left > TimeSpan.Zero);
        var inquest = new Inquest(kills.WhoKilled, guard, self, OwnExes.In(AppContext.BaseDirectory), log.Write, stop.Token, isUpdate: IsUpdate);
        // В стороне: окно и журнал не должны ждать чтения записи.
        if (previous != PreviousRun.Killed)
            kills.Start();
        else
            Background.Start(() => inquest.ServiceKilled(previousPid, previousSince.UtcDateTime), log.Write);
        guard.Lost += (pid, since) => Background.Start(() => inquest.GuardLost(pid, since), log.Write);
        guard.Broken += (kind, pid, since) => Background.Start(() => inquest.GuardBroken(kind, pid, since), log.Write);
        guard.Noted += (kind, exe) => self.Add(kind, new Culprit(exe, null, null));
        guard.Ended += End;
        await RunAsync(guard, options, stop.Token, log.Write, guard, () => ended, self, defense, window => kills.WhoKilled(window.Pid, window.StartTime.UtcDateTime)?.By);
        marker.Clear();
        log.Write("служба остановлена");
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        log.Write(ex.ToString());
        marker.Crash();
        throw;
    }
}

static async Task RunAsync(
    IGuard guard, ServiceOptions options, CancellationToken ct, Action<string>? log = null,
    IAccess? access = null, Func<bool>? closeWindows = null,
    SelfJournal? self = null, SelfDefense? defense = null, Func<ProcessKey, Culprit?>? whoKilled = null)
{
    log ??= Console.WriteLine;
    var vaults = guard as IVaultGuard;
    using var journal = new Journal(Path.Combine(options.DataDirectory, "journal.jsonl"), hold: !options.Console);
    access ??= new AccessGate(Path.Combine(options.DataDirectory, "access.json"));
    using var host = new GuardHost(guard, journal, access: access, self: self)
    {
        Registry = new ProgramRegistry(guard, Path.Combine(options.DataDirectory, "choices.json"),
            sid => UserScan.Run(sid, vaults?.Vaults, log), vaults is null ? null : () => vaults.Vaults.Places, recognize: UserScan.Recognize,
            hasData: vaults is null ? null : id => vaults.Vaults.HasFiles(id)),
    };
    host.Faulted += ex => log("Журнал не записан: " + ex.Message);
    host.EventChanged += e => log(
        $"{e.Time:HH:mm:ss} {e.Process.ImagePath} (pid {e.Process.Pid}), попыток {e.Attempts}, {e.Decision}");
    await Task.Run(host.Start, CancellationToken.None);
    if (guard is RemoteGuard remote)
        remote.PauseLost += host.Resume;
    // В консольном режиме окно запускает разработчик, служба за ним не следит.
    using var keeper = options.Console ? null : new AppKeeper(
        options.AppPath, log, host.Resume, (crashed, window) => Background.Start(() =>
        {
            if (crashed)
                self?.Add(SelfEventKind.WindowCrashed);
            else
                self?.Add(SelfEventKind.WindowKilled, whoKilled?.Invoke(window));
        }, log), windows => (guard as RemoteGuard)?.SetWindows(windows));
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
            defense.Locked = access.State.HasRecoveryKey && !paused && (guard as RemoteGuard)?.Updating != true;
            // Права на сотни файлов меняются не мгновенно, а ответа на PIN ждёт человек.
            Background.Start(defense.Apply, log);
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
        if (guard is RemoteGuard link)
            link.UpdatingChanged += Refresh;
        // Служба могла стартовать раньше стража и не знать, что ключ уже есть.
        access.StateChanged += _ => Refresh();
        Refresh();
        Background.Start(defense.HoldProgram, log);
    }

    using var recheck = vaults is not null ? new Recheck(() => Recheck.Look(vaults.Vaults.Exes), () =>
    {
        foreach (var user in vaults.Vaults.Owners)
            host.Registry.Check(user.Key, [.. user]);
    }, log) : null;
    if (recheck is not null)
        host.PausedChanged += value => recheck.Paused = value;
    recheck?.Start();

    var verifier = new ExePathClientVerifier(options.AppPath, keeper is null ? null : keeper.Owns);
    var server = new PipeServer(host, verifier, options.PipeName, log);
    server.Taken += other => Background.Start(() =>
    {
        log($"канал службы занял {ExePathClientVerifier.TryGetImagePath(other.Pid)}, pid {other.Pid}");
        vaults?.Accuse(other, DenialReason.TookPipe);
    }, log);
    keeper?.Start();
    // В консоли стража нет, PIN принимаем сами.
    if (access is AccessGate gate)
        _ = new PinServer(gate, verifier, PinServer.NameFor(options.PipeName), log).RunAsync(ct);
    await server.RunAsync(ct);
    if (closeWindows?.Invoke() == true)
        keeper?.CloseWindows();
}
