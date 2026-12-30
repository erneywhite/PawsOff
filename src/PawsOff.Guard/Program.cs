using System.ComponentModel;
using System.Diagnostics;
using PawsOff.Core;
using PawsOff.Hosting;
using PawsOff.Ipc;
using PawsOff.Protection;

// Страж: держит тома, решает, кого пустить, замораживает чужих и один проверяет PIN. Всё, без чего можно обойтись,
// живёт в основной службе: чем меньше здесь кода, тем реже он падает и обновляется, а его падение видят программы.
var here = AppContext.BaseDirectory;
if (args is ["--unlock"])
{
    using var idle = new SelfDefense(ServiceNames.Repair, here);
    return WindowsService.Run(ServiceNames.Repair, (_, ct) => UnlockAsync(ct), idle) ? 0 : 1;
}

using var defense = new SelfDefense(ServiceNames.Guard, here);
Action<string>? returned = null;
Action<int?, string>? left = null;
if (WindowsService.Run(ServiceNames.Guard, (arguments, ct) => GuardAsync(arguments, defense, ct), defense, why => returned?.Invoke(why), (session, why) => left?.Invoke(session, why)))
    return 0;
Console.Error.WriteLine("Запуск не из диспетчера служб.");
return 1;

// Свой страж не запускается, и PIN проверить некому. Установщик заводит нас временной службой из своей папки: по ключу
// восстановления открываем программу для замены файлов. Папки остаются закрытыми, настройки не трогаем.
async Task UnlockAsync(CancellationToken ct)
{
    var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PawsOff");
    SystemFolders.EnsurePrivate(data);
    var log = new ServiceLog(Path.Combine(data, "guard.log"));
    var program = Path.GetFullPath(Path.Combine(here, "..", "..", "PawsOff"));
    log.Write("починка: жду ключ восстановления");
    using var access = new AccessGate(Path.Combine(data, "access.json"));
    IReadOnlyList<RecoveryProblem> Unlock()
    {
        var configPath = Path.Combine(data, "guard.json");
        try
        {
            GuardConfig.Load(configPath);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidDataException or IOException)
        {
            // Дело в настройках: новый страж упадёт на них так же, как прежний.
            return [new(RecoveryTrouble.Settings, configPath, Detail: ex.Message)];
        }

        // Прежний страж может подняться посреди починки: с разрешением он самозащиту не включит.
        new UpdatePermit(Path.Combine(data, "update.txt")).Give();
        // Основная служба без стража и автозапуска останавливается сама. Установщик автозапуск вернёт.
        RecoveryProblem[] problems = [.. StopForGood()];
        foreach (var problem in problems)
            log.Write("починка: " + problem);
        foreach (var (service, folder) in new[] { (ServiceNames.Main, program), (ServiceNames.Guard, Path.Combine(program, "Guard")) })
        {
            using var defense = new SelfDefense(service, folder) { Log = log.Write };
            defense.Apply();
        }

        return [];
    }

    using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
    limit.CancelAfter(TimeSpan.FromMinutes(2));
    await new RecoveryServer(access, Unlock, log.Write, title: "починка").RunAsync(limit.Token);
}

async Task GuardAsync(string[] arguments, SelfDefense defense, CancellationToken ct)
{
    // Охрана должна подняться раньше программ из автозапуска.
    Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High;
    var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    var data = Path.Combine(common, "PawsOff");
    SystemFolders.EnsurePrivate(data);
    var log = new ServiceLog(Path.Combine(data, "guard.log"));
    var marker = new RunMarker("GuardRunning");
    try
    {
        log.Write("страж стартует");
        defense.Log = log.Write;
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            marker.Crash();
            log.Write("страж падает: " + e.ExceptionObject);
        };
        try
        {
            ServiceRecovery.Ensure(ServiceNames.Guard);
        }
        catch (Win32Exception ex)
        {
            log.Write("автоперезапуск не настроен: " + ex.Message);
        }

        var configPath = Path.Combine(data, "guard.json");
        GuardConfig config;
        try
        {
            config = GuardConfig.Load(configPath);
        }
        // Обычной работе без настроек лучше не начинаться: папки останутся закрытыми. А аварийный выход нужен как раз сейчас.
        catch (Exception ex) when (arguments.Contains(ServiceRecovery.RecoverArgument) && ex is System.Text.Json.JsonException or InvalidDataException or IOException)
        {
            log.Write("настройки охраны не читаются, данные ищу по ссылкам: " + ex.Message);
            config = new();
        }

        using var access = new AccessGate(Path.Combine(data, "access.json"), hold: true);
        // Раньше всего долгого: до этой строки службу можно остановить.
        var permit = new UpdatePermit(Path.Combine(data, "update.txt"));
        var updating = permit.Left > TimeSpan.Zero;
        if (updating)
            log.Write("идёт обновление, самозащиту пока не включаю");
        else
            // Осталось от оборванного обновления: после перезагрузки счёт времени начнётся заново, и оно снова стало бы годным.
            permit.TryTake();
        defense.Locked = access.State.HasRecoveryKey && !updating;
        defense.Hold([configPath]);
        var mounts = Path.Combine(common, "PawsOffMnt");
        var lifted = false;
        using var guard = new WinFspGuard(config, data, mounts, log.Write, changed =>
        {
            // Мы сами держим файл открытым, чтобы его не подменили; на миг записи отпускаем.
            defense.Release(configPath);
            try
            {
                changed.Save(configPath);
            }
            finally
            {
                // Охрану снимают: уборка приманок тоже сохраняет настройки, а последнюю запись ещё делать.
                if (!lifted)
                    defense.Hold([configPath]);
            }
        });
        using var safe = new SafeKeeper(data, mounts, access.IsCurrentKey, () => guard.Vaults.All.SelectMany(v => new[] { v.View, v.Real }).Where(p => p.Length > 0), log.Write);
        access.KeyChanging = safe.PreparePhrase;
        // Сразу, а не в фоне: перед сном второго шанса не будет.
        left = safe.Left;
        var server = new GuardServer(guard, access, new ExePathClientVerifier(Path.GetFullPath(Path.Combine(here, "..", "PawsOff.Service.exe"))), log: log.Write);
        var pins = new PinServer(access, new ExePathClientVerifier(Path.GetFullPath(Path.Combine(here, "..", "PawsOff.App.exe")), server.OwnsWindow), log: log.Write, safe: safe,
            // Папка рядом с программой, писать в неё может только администратор.
            setup: new ExePathClientVerifier(Path.GetFullPath(Path.Combine(here, "..", "..", "PawsOff.Setup", "PawsOff.App.exe")), elevated: true), open: () => guard.Open) { IsUpdating = updating, Lift = LiftForGood, Quarantine = guard.Quarantine };
        server.Updating = updating;
        server.Forged += pins.Alarm;
        void Accuse(ProcessKey other) => Background.Start(() =>
        {
            log.Write($"канал стража занял {ExePathClientVerifier.TryGetImagePath(other.Pid)}, pid {other.Pid}");
            guard.Accuse(other, DenialReason.TookPipe);
        }, log.Write);
        server.Taken += Accuse;
        pins.Taken += Accuse;
        returned = why => Background.Start(() => server.EndPause(why), log.Write);
        void OpenMain()
        {
            using var main = new SelfDefense(ServiceNames.Main, Path.GetFullPath(Path.Combine(here, ".."))) { Log = log.Write };
            main.Apply();
        }

        IReadOnlyList<RecoveryProblem> Lift()
        {
            lifted = true;
            defense.Release(configPath);
            defense.Locked = false;
            // Основная служба могла не ответить, а её папку после этого человек захочет удалить.
            OpenMain();
            // Своя папка внутри той, поэтому второй.
            defense.Apply();
            var problems = Dismantle(guard, configPath);
            return [.. problems, .. FindLost(problems), .. StopForGood(), .. guard.StillFrozen.Select(p => new RecoveryProblem(RecoveryTrouble.Frozen, p))];
        }

        IReadOnlyList<RecoveryProblem> FindLost(IReadOnlyList<RecoveryProblem> known)
        {
            try
            {
                return LostVaults.Return(data, mounts, known);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.Write("потерянные папки не проверены: " + ex.Message);
                return [];
            }
        }

        // Не вышло с первого раза, просят снова: стража после этого останавливает сам удаляющий.
        IReadOnlyList<RecoveryProblem> LiftForGood()
        {
            log.Write("программу удаляют, снимаю охрану");
            // Основная служба по этому знаку снимает и свою самозащиту.
            server.Updating = true;
            RecoveryProblem[] problems = [.. Lift(), .. safe.Leave()?.Problems ?? []];
            foreach (var problem in problems)
                log.Write("удаление: " + problem);
            return problems;
        }

        var recovery = new RecoveryServer(access, () =>
        {
            server.Note(SelfEventKind.Emergency);
            return Lift();
        }, log.Write, safe.Leave);
        if (arguments.Contains(ServiceRecovery.RecoverArgument))
        {
            log.Write("охрана не включается: ждём ключ восстановления");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromMinutes(5));
            // Выход с ошибкой: Windows поднимет службу заново, уже с охраной.
            if (!await recovery.RunAsync(limit.Token) && !ct.IsCancellationRequested)
                throw new TimeoutException("ключ не ввели, возвращаюсь к обычной работе");
            // Стража, который до этого падал, Windows уже собралась поднять снова, самое долгое через пять секунд. Пока мы
            // работаем, ей поднимать нечего.
            if (!ct.IsCancellationRequested)
                await Task.WhenAny(Task.Delay(TimeSpan.FromSeconds(7), ct));
            return;
        }

        var (previous, previousPid, previousSince) = marker.Set(Environment.ProcessPath!);
        if (previous != PreviousRun.Finished)
        {
            log.Write(previous == PreviousRun.Crashed ? "прошлый раз страж упал" : "прошлый раз стража закрыли силой");
            server.Note(previous == PreviousRun.Crashed ? SelfEventKind.Crashed : SelfEventKind.Killed, previousPid, previousSince);
        }

        guard.CodeUpdated += exe => server.Note(SelfEventKind.NewCode, exe: exe);
        server.Listen();
        // «Запущен» докладываем после включения охраны: вход в Windows не должен её обогнать. Но зависшая
        // охрана не должна и запереть компьютер, поэтому ждём не дольше 15 секунд: данные при этом закрыты.
        var started = Task.Run(guard.Start, CancellationToken.None);
        if (started.Wait(TimeSpan.FromSeconds(15), CancellationToken.None))
            await started;
        else
        {
            log.Write("охрана поднимается дольше 15 секунд");
            _ = started.ContinueWith(t => log.Write(t.Exception is { } failed ? "охрана не поднялась: " + failed : "охрана поднялась"), TaskScheduler.Default);
        }

        // После программ и отдельно: сбой сейфа их не касается.
        Background.Start(safe.Start, log.Write);

        var paused = false;
        void Refresh()
        {
            defense.Locked = access.State.HasRecoveryKey && !paused && !server.Updating && !lifted;
            // Права на сотни файлов меняются не мгновенно, а ответа на PIN ждёт человек.
            Background.Start(defense.Apply, log.Write);
        }

        server.PausedChanged += value =>
        {
            paused = value;
            Refresh();
        };
        // Установщик могли закрыть силой, а окно с введённым PIN забыть открытым.
        void ExpireUpdate() => _ = Task.Delay(permit.Left + TimeSpan.FromSeconds(1), ct).ContinueWith(_ =>
        {
            if (!server.Updating || permit.Left > TimeSpan.Zero)
                return;
            log.Write("обновление не закончилось, возвращаю самозащиту");
            pins.IsUpdating = server.Updating = false;
            Refresh();
        }, TaskContinuationOptions.NotOnCanceled);

        if (updating)
            ExpireUpdate();
        pins.Updating += on =>
        {
            if (on)
                permit.Give();
            else
                permit.Take();
            server.Updating = on;
            Refresh();
            if (!on)
                return;
            ExpireUpdate();
            // Установщик ждёт ответа и сразу остановит службы, поэтому не в фоне. Сначала папка службы: наша внутри неё.
            OpenMain();
            defense.Apply();
        };
        access.Happened += kind =>
        {
            if (kind is not (SelfEventKind.PinSet or SelfEventKind.KeyChanged))
                return;
            Refresh();
            Background.Start(safe.SettlePhrase, log.Write);
        };
        Refresh();
        Background.Start(defense.HoldProgram, log.Write);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var emergency = Task.Run(async () =>
        {
            if (!await recovery.RunAsync(stop.Token))
                return;
            await server.EndAsync();
            stop.Cancel();
        }, CancellationToken.None);
        await Task.WhenAll(server.RunAsync(stop.Token), pins.RunAsync(stop.Token));
        stop.Cancel();
        await emergency;
        marker.Clear();
        log.Write("страж остановлен");
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        log.Write(ex.ToString());
        marker.Crash();
        throw;
    }
}

// Что вернулось на место, из настроек убираем, прежний файл остаётся рядом. Что не вернулось, остаётся
// в настройках: команду можно повторить.
static IReadOnlyList<RecoveryProblem> Dismantle(WinFspGuard guard, string configPath)
{
    var config = guard.Config;
    var problems = guard.Dismantle();
    try
    {
        if (File.Exists(configPath))
            File.Copy(configPath, $"{configPath}.{DateTime.Now:yyyyMMdd-HHmmss}");
        (config with { Vaults = [.. config.Vaults.Where(v => problems.ContainsKey(v.Id))], Decoys = new() { Enabled = config.Decoys.Enabled } }).Save(configPath);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        return [.. problems.Values, new(RecoveryTrouble.Settings, configPath, Detail: ex.Message)];
    }

    return [.. problems.Values];
}

static IEnumerable<RecoveryProblem> StopForGood()
{
    foreach (var service in new[] { ServiceNames.Main, ServiceNames.Guard })
    {
        RecoveryProblem? failed = null;
        try
        {
            ServiceRecovery.DisableAutostart(service);
        }
        catch (Win32Exception ex)
        {
            failed = new(RecoveryTrouble.Autostart, service, Detail: ex.Message);
        }

        if (failed is not null)
            yield return failed;
    }
}
