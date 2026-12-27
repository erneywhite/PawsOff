using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using PawsOff.Hosting;

namespace PawsOff.Setup;

/// <summary>Первая установка: на компьютере Pawsoff ещё нет.</summary>
/// <param name="source">Папка, куда пускач распаковал файлы. Мы сами запущены из неё.</param>
public sealed class FreshInstall(string source)
{
    private static readonly TimeSpan ServiceLimit = TimeSpan.FromSeconds(60), WindowLimit = TimeSpan.FromSeconds(30);

    public static string Folder { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawsOff");
    public static string App => Path.Combine(Folder, "PawsOff.App.exe");
    internal static string Shortcut => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "Pawsoff.lnk");

    /// <summary>Папка журнала. Данные самой программы открыты только SYSTEM, и показать их человеку нельзя.</summary>
    public static string LogFolder { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Logs", "PawsOff");
    public static string LogFile => Path.Combine(LogFolder, "setup.log");

    public static bool IsInstalled => ServiceControl.Exists(ServiceNames.Main) || ServiceControl.Exists(ServiceNames.Guard);

    public SetupResult Run(Action<SetupPart, double> progress, CancellationToken stop)
    {
        Directory.CreateDirectory(LogFolder);
        using var log = new ServiceLog(LogFile);
        log.Write($"установка, версия {typeof(FreshInstall).Assembly.GetName().Version}, Windows {Environment.OSVersion.Version}");
        var files = new ProgramFolder(source, Folder);
        // Пакет берём из распакованной папки, чтобы отмена могла снять WinFsp и после удаления программы.
        var driver = new WinFspDriver(Path.Combine(source, "WinFsp", WinFspDriver.FileName));
        var result = new StepRunner(
        [
            new(SetupPart.Files, files.Install),
            new(SetupPart.CheckDriver, _ => driver.Check()),
            new(SetupPart.Driver, driver.Install),
            new(SetupPart.Guard, context =>
            {
                SetAsideForeign(context);
                // Окно переживает службу и держит файлы.
                context.OnFail("окно", CloseWindows);
                Add(context, ServiceNames.Guard, "Pawsoff Guard", Path.Combine(Folder, "Guard", "PawsOff.Guard.exe"), null);
            }),
            new(SetupPart.Service, context => Add(context, ServiceNames.Main, "Pawsoff", Path.Combine(Folder, "PawsOff.Service.exe"), ServiceNames.Guard)),
            new(SetupPart.Open, Open),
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

        return result;
    }

    // Без перезагрузки драйвер ещё не тот, и охрана бы не включилась. Службы запустит сама Windows, а они откроют окно.
    private static void Add(SetupContext context, string name, string title, string exe, string? dependsOn)
    {
        context.OnFail("служба " + name, () => ServiceControl.Remove(name, ServiceLimit));
        ServiceControl.Create(name, title, exe, dependsOn);
        if (!context.NeedsReboot)
            ServiceControl.Launch(name, ServiceLimit);
    }

    internal static void CloseWindows()
    {
        foreach (var process in System.Diagnostics.Process.GetProcessesByName(Path.GetFileNameWithoutExtension(App)))
        {
            using (process)
            {
                if (!string.Equals(PawsOff.Ipc.ExePathClientVerifier.TryGetImagePath(process.Id), App, StringComparison.OrdinalIgnoreCase))
                    continue;
                process.Kill();
                process.WaitForExit(5000);
            }
        }
    }

    /// <summary>
    /// Папку в ProgramData может завести любая программа, и страж в чужой работать откажется. Отодвигаем её, не удаляя.
    /// </summary>
    private static void SetAsideForeign(SetupContext context)
    {
        var data = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        foreach (var path in new[] { "PawsOff", "PawsOffMnt" }.Select(name => Path.Combine(data, name)))
        {
            if (!Directory.Exists(path) && !File.Exists(path) || IsTrusted(path))
                continue;
            var aside = $"{path}.foreign-{DateTime.Now:yyyyMMdd-HHmmss}";
            Directory.Move(path, aside);
            context.Log($"{path} создала не Windows и не администратор, теперь это {aside}");
        }
    }

    private static bool IsTrusted(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            return false;
        try
        {
            return new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner
                && (owner.IsWellKnown(WellKnownSidType.LocalSystemSid) || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));
        }
        catch (UnauthorizedAccessException)
        {
            // Закрыта даже от администратора: так закрывает страж прошлой установки.
            return true;
        }
    }

    private static void Open(SetupContext context)
    {
        context.OnFail("ярлык", () => File.Delete(Shortcut));
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", throwOnError: true)!)!;
        var link = shell.CreateShortcut(Shortcut);
        link.TargetPath = App;
        link.Save();
        context.OnFail("запись о программе", InstallRecord.Remove);
        InstallRecord.Write();
        if (context.NeedsReboot)
            return;
        WaitForWindow(context);
        // Служба могла доложить, что работает, и сразу упасть.
        if (!UpdateInstall.IsHealthy || !UpdateInstall.Finish(null, context.Log))
            throw new SetupException(SetupProblem.Service, "службы запустились, но не отвечают");
    }

    /// <summary>Окно открывает служба. Не дождались: программа всё равно стоит и работает, отменять незачем.</summary>
    internal static void WaitForWindow(SetupContext context)
    {
        var until = Environment.TickCount64 + (long)WindowLimit.TotalMilliseconds;
        // Настройки остались от прошлой установки: мастер не нужен, и окно ждёт у часов. Второй запуск просит его показаться.
        var ask = Environment.TickCount64 + 3000;
        while (!VisibleWindow.Of(App))
        {
            if (Environment.TickCount64 > ask)
            {
                ask = long.MaxValue;
                using (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(App) { UseShellExecute = false, WorkingDirectory = Environment.SystemDirectory }))
                    context.Log("прошу окно показаться");
            }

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

/// <summary>Есть ли на экране окно программы с заголовком.</summary>
internal static class VisibleWindow
{
    public static bool Of(string exe)
    {
        var found = false;
        EnumWindows((window, _) =>
        {
            if (!IsWindowVisible(window) || GetWindowTextLength(window) == 0 || GetWindowThreadProcessId(window, out var pid) == 0
                || !string.Equals(PawsOff.Ipc.ExePathClientVerifier.TryGetImagePath(pid), exe, StringComparison.OrdinalIgnoreCase))
                return true;
            found = true;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    private delegate bool Each(IntPtr window, IntPtr state);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(Each each, IntPtr state);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll", EntryPoint = "GetWindowTextLengthW")]
    private static extern int GetWindowTextLength(IntPtr window);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
}
