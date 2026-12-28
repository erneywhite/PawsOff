using System.ComponentModel;
using System.Diagnostics;
using PawsOff.Hosting;
using PawsOff.Ipc;

namespace PawsOff.Setup;

/// <summary>
/// Новая версия поверх прежней. Пока службы стоят, папки закрыты от всех: ссылка на их месте ведёт в никуда. Не вышло,
/// возвращаем прежние файлы и запускаем прежние службы.
/// shortcut: настройки, которые новая версия успела переписать, назад не возвращаются. Поменяется их вид так, что прежняя их
/// не прочтёт, понадобится копия.
/// </summary>
/// <param name="source">Папка, куда пускач распаковал новую версию. Мы сами запущены из неё.</param>
/// <param name="link">Связь со стражем, который уже принял PIN; null, если он не работает и файлы не заперты.</param>
/// <param name="quit">Выйти из программ под охраной. Сам записывает, как при сбое запустить их снова.</param>
/// <param name="recheck">Прямо перед остановкой служб: не запустилось ли что-то снова.</param>
/// <param name="restart">Запустить их снова.</param>
public sealed class UpdateInstall(string source, GuardLink? link, Action<SetupContext> quit, Action<SetupContext> recheck, Action restart)
{
    private static readonly TimeSpan ServiceLimit = TimeSpan.FromSeconds(60), GuardLimit = TimeSpan.FromSeconds(30), WindowLimit = TimeSpan.FromSeconds(30);
    public static string GuardExe { get; } = Path.Combine(FreshInstall.Folder, "Guard", "PawsOff.Guard.exe");

    /// <summary>Какая версия стоит; null, если файлов нет.</summary>
    public static Version? Installed()
    {
        var exe = Path.Combine(FreshInstall.Folder, "PawsOff.Service.exe");
        if (!File.Exists(exe))
            return null;
        var info = FileVersionInfo.GetVersionInfo(exe);
        return new(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
    }

    public static Version Ours { get; } = typeof(UpdateInstall).Assembly.GetName().Version is { } v ? new(v.Major, v.Minor, v.Build) : new(0, 0, 0);

    public static bool IsHealthy => ServiceControl.IsRunning(ServiceNames.Guard) && ServiceControl.IsRunning(ServiceNames.Main);

    /// <summary>Самозащита снята: папку можно менять и без стража. Так бывает до настройки и после аварийного выхода.</summary>
    public static bool IsUnlocked => !Directory.Exists(FreshInstall.Folder)
        || SelfDefense.IsOpen(new DirectoryInfo(FreshInstall.Folder).GetAccessControl(System.Security.AccessControl.AccessControlSections.Access));

    public SetupResult Run(Action<SetupPart, double> progress, CancellationToken stop)
    {
        Directory.CreateDirectory(FreshInstall.LogFolder);
        using var log = new ServiceLog(FreshInstall.LogFile);
        log.Write($"обновление, {Installed()?.ToString() ?? "файлов нет"} → {Ours}, Windows {Environment.OSVersion.Version}");
        // При обновлении не возвращаем: ярлык мог убрать сам человек.
        var repair = Installed() is not { } now || now == Ours;
        var files = new ProgramFolder(source, FreshInstall.Folder);
        var driver = new WinFspDriver(Path.Combine(source, "WinFsp", WinFspDriver.FileName));
        var result = new StepRunner(
        [
            // Части лапы те же, что при установке, а дела другие.
            new(SetupPart.Files, quit),
            new(SetupPart.CheckDriver, context =>
            {
                driver.Check();
                files.Copy(context);
            }),
            new(SetupPart.Driver, context =>
            {
                recheck(context);
                context.OnFail("прежние службы", () =>
                {
                    Start(log.Write);
                    // Страж мог и не останавливаться, тогда место занято нашей же связью.
                    if (link is null || !Finish(link, log.Write))
                        Finish(null, log.Write);
                });
                Stop();
                // Только теперь: том стража держал бы драйвер занятым.
                driver.Install(context);
                files.Swap(context);
            }),
            new(SetupPart.Guard, context =>
            {
                context.OnFail("новые службы", Stop);
                Enable();
                if (!context.NeedsReboot)
                    ServiceControl.Launch(ServiceNames.Guard, ServiceLimit);
            }),
            new(SetupPart.Service, context =>
            {
                if (!context.NeedsReboot)
                    ServiceControl.Launch(ServiceNames.Main, ServiceLimit);
            }),
            new(SetupPart.Open, context =>
            {
                if (context.NeedsReboot)
                {
                    InstallRecord.Write();
                    return;
                }

                WaitForWindow(context);
                // Служба могла доложить, что работает, и сразу упасть.
                if (!IsHealthy || !Finish(null, log.Write))
                    throw new SetupException(SetupProblem.Service, "новая версия запустилась, но не отвечает");
                if (repair && !File.Exists(FreshInstall.Shortcut))
                    FreshInstall.MakeShortcut();
                InstallRecord.Write();
                restart();
            }),
        ], progress, log.Write).Run(stop);

        if (result.End is SetupEnd.Done or SetupEnd.Reboot)
        {
            try
            {
                files.Forget();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.Write("прежняя папка осталась: " + ex.Message);
            }
        }
        else
            // До служб не дошло, прежний страж тот же: пусть сразу запрёт файлы.
            Finish(link, log.Write);

        return result;
    }

    private static void Enable()
    {
        foreach (var service in ProgramServices.All)
            service.Restore();
    }

    private static void Start(Action<string> log)
    {
        Enable();
        ServiceControl.Launch(ServiceNames.Guard, ServiceLimit);
        ServiceControl.Launch(ServiceNames.Main, ServiceLimit);
        log("прежние службы запущены");
    }

    /// <summary>Отвечает ли страж. Заодно возвращает ему самозащиту.</summary>
    internal static bool Finish(GuardLink? link, Action<string> log)
    {
        if (link is null && !ServiceControl.IsRunning(ServiceNames.Guard))
            return false;
        using var own = link is null ? GuardLink.ConnectAsync(GuardExe, GuardLimit, log).GetAwaiter().GetResult() : null;
        return (link ?? own)?.FinishAsync().GetAwaiter().GetResult() == true;
    }

    // Сначала основная: она подняла бы стража снова. Окно после неё: его подняла бы она.
    internal static void Stop()
    {
        ServiceControl.Halt(ServiceNames.Main, ServiceLimit);
        // Силой окно закрываем, только если само не вышло: от убитого у часов остаётся мёртвый значок.
        RestartManager.Shutdown(Windows());
        WaitForNoWindows(TimeSpan.FromSeconds(3));
        FreshInstall.CloseWindows();
        CloseMenuHosts();
        ServiceControl.Halt(ServiceNames.Guard, ServiceLimit);
    }

    /// <summary>Пункт «Убрать в сейф» Windows держит в отдельном процессе ещё долго после меню, а с ним и нашу папку.</summary>
    private static void CloseMenuHosts()
    {
        foreach (var process in Process.GetProcessesByName("dllhost"))
        {
            using (process)
            {
                try
                {
                    if (!process.Modules.Cast<ProcessModule>().Any(m => m.FileName.StartsWith(FreshInstall.Folder + '\\', StringComparison.OrdinalIgnoreCase)))
                        continue;
                    process.Kill();
                    process.WaitForExit(5000);
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                {
                    // Закрылся сам, или это не наш.
                }
            }
        }
    }

    internal static bool WaitForNoWindows(TimeSpan limit)
    {
        for (var until = Environment.TickCount64 + (long)limit.TotalMilliseconds; Windows().Length > 0; Thread.Sleep(100))
        {
            if (Environment.TickCount64 > until)
                return false;
        }

        return true;
    }

    private static int[] Windows() => [.. Process.GetProcessesByName(Path.GetFileNameWithoutExtension(FreshInstall.App)).Select(p =>
    {
        using (p)
            return p.Id;
    }).Where(pid => FreshInstall.App.Equals(ExePathClientVerifier.TryGetImagePath(pid), StringComparison.OrdinalIgnoreCase))];

    // Окно настроенной программы ждёт в трее, поэтому смотрим на процесс.
    private static void WaitForWindow(SetupContext context)
    {
        var until = Environment.TickCount64 + (long)WindowLimit.TotalMilliseconds;
        while (Windows().Length == 0)
        {
            if (Environment.TickCount64 > until)
            {
                context.Log("окно за полминуты не открылось");
                context.WindowIsLate = true;
                return;
            }

            Thread.Sleep(50);
        }
    }
}
