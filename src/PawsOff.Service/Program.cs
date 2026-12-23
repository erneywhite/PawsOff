using PawsOff.Core;
using PawsOff.Ipc;
using PawsOff.Protection;
using PawsOff.Service;

Console.OutputEncoding = System.Text.Encoding.UTF8;
if (args is ["--recover"])
    return await RecoveryCommand.RunAsync("PawsOff");

var options = ServiceOptions.Parse(args);
if (options.Error is not null)
{
    Console.Error.WriteLine(options.Error);
    return 2;
}

if (!options.Console)
{
    var ran = WindowsService.Run("PawsOff", (arguments, ct) => GuardAsync(options, arguments, ct));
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

static async Task GuardAsync(ServiceOptions options, string[] arguments, CancellationToken ct)
{
    // Охрана должна подняться раньше программ из автозапуска.
    System.Diagnostics.Process.GetCurrentProcess().PriorityClass = System.Diagnostics.ProcessPriorityClass.High;
    SystemFolders.EnsurePrivate(options.DataDirectory);
    var log = new ServiceLog(Path.Combine(options.DataDirectory, "service.log"));
    try
    {
        log.Write("служба стартует");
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
        var access = new AccessGate(Path.Combine(options.DataDirectory, "access.json"));
        var guard = new WinFspGuard(config, options.DataDirectory, options.MountDirectory, log.Write);
        var recovery = new RecoveryServer(access, () => Dismantle(guard, config, configPath), log.Write);
        if (arguments.Contains(ServiceRecovery.RecoverArgument))
        {
            log.Write("охрана не включается: ждём ключ восстановления");
            using (guard)
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                limit.CancelAfter(TimeSpan.FromMinutes(5));
                if (await recovery.RunAsync(limit.Token))
                    StopForGood(log.Write);
                // Выход с ошибкой: Windows поднимет службу заново, уже с охраной.
                else if (!ct.IsCancellationRequested)
                    throw new TimeoutException("ключ не ввели, возвращаюсь к обычной работе");
            }

            return;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var recovered = false;
        var emergency = Task.Run(async () =>
        {
            if (!await recovery.RunAsync(stop.Token))
                return;
            recovered = true;
            StopForGood(log.Write);
            stop.Cancel();
        }, CancellationToken.None);
        await RunAsync(guard, options, stop.Token, log.Write, access, () => recovered);
        stop.Cancel();
        await emergency;
        log.Write("служба остановлена");
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        log.Write(ex.ToString());
        throw;
    }
}

// Что вернулось на место, из настроек убираем, прежний файл остаётся рядом. Что не вернулось, остаётся
// в настройках: команду можно повторить.
static IReadOnlyList<string> Dismantle(WinFspGuard guard, GuardConfig config, string configPath)
{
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

static void StopForGood(Action<string> log)
{
    try
    {
        ServiceRecovery.DisableAutostart("PawsOff");
    }
    catch (System.ComponentModel.Win32Exception ex)
    {
        log("автозапуск не выключен: " + ex.Message);
    }
}

static async Task RunAsync(
    IGuard guard, ServiceOptions options, CancellationToken ct, Action<string>? log = null,
    AccessGate? access = null, Func<bool>? closeWindows = null)
{
    log ??= Console.WriteLine;
    var journal = new Journal(Path.Combine(options.DataDirectory, "journal.jsonl"));
    using var host = new GuardHost(guard, journal, access: access ?? new AccessGate(Path.Combine(options.DataDirectory, "access.json")));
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
    using var keeper = options.Console ? null : new AppKeeper(options.AppPath, log, host.Resume);
    if (keeper is not null)
        host.PausedChanged += keeper.SetPaused;
    var server = new PipeServer(
        host, new ExePathClientVerifier(options.AppPath, keeper is null ? null : keeper.Owns), options.PipeName, log);
    keeper?.Start();
    await server.RunAsync(ct);
    if (closeWindows?.Invoke() == true)
        keeper?.CloseWindows();
}
