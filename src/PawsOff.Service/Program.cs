using PawsOff.Core;
using PawsOff.Ipc;
using PawsOff.Service;

Console.OutputEncoding = System.Text.Encoding.UTF8;
var options = ServiceOptions.Parse(args);
if (options.Error is not null)
{
    Console.Error.WriteLine(options.Error);
    return 2;
}

if (!options.Console)
{
    // Настоящей охраны ещё нет: под видом службы выдуманные события не показываем.
    var ran = WindowsService.Run("PawsOff", ct => RunAsync(new NullGuard(), options, ct));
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

static async Task RunAsync(IGuard guard, ServiceOptions options, CancellationToken ct)
{
    // shortcut: права на папку данных не выставляются; установщик должен закрыть её от записи всем, кроме SYSTEM.
    var journal = new Journal(Path.Combine(options.DataDirectory, "journal.jsonl"));
    using var host = new GuardHost(guard, journal);
    host.Faulted += ex => Console.Error.WriteLine("Журнал не записан: " + ex.Message);
    host.EventChanged += e => Console.WriteLine(
        $"{e.Time:HH:mm:ss} {e.Process.ImagePath} (pid {e.Process.Pid}), попыток {e.Attempts}, {e.Decision}");
    host.Start();
    var server = new PipeServer(host, new ExePathClientVerifier(options.AppPath), options.PipeName, Console.WriteLine);
    await server.RunAsync(ct);
}
