using System.Runtime.InteropServices;
using Microsoft.Win32;
using PawsOff.Core;
using PawsOff.Hosting;

namespace PawsOff.Setup;

/// <param name="Data">Стереть журнал, настройки и карантин.</param>
/// <param name="Safe">Где остаётся зашифрованный сейф.</param>
public sealed record RemovalWish(bool Data, string? Safe);

/// <summary>
/// Удаление программы. Пока папки не вернулись на место, ни служб, ни файлов не трогаем: вернуть их потом было бы некому.
/// Отмены после этого нет, но любой шаг можно повторить.
/// </summary>
/// <param name="source">Копия программы, из которой запущены мы сами.</param>
/// <param name="link">Связь со стражем, принявшим PIN; null, если охрана уже снята аварийной командой или её не включали.</param>
/// <param name="quit">Выйти из программ под охраной.</param>
/// <param name="recheck">Не запустилось ли что-то снова.</param>
/// <param name="forget">Убрать следы в профиле человека, от его имени. true, если вместе с настройками окна.</param>
/// <param name="restart">Запустить программы снова.</param>
public sealed class RemovalInstall(string source, GuardLink? link, Action<SetupContext> quit, Action<SetupContext> recheck, Func<bool, bool> forget, Action restart)
{
    private static readonly TimeSpan ServiceLimit = TimeSpan.FromSeconds(60), ForgetLimit = TimeSpan.FromSeconds(90);
    private readonly List<string> _left = [];

    /// <summary>Что страж вернуть или поправить не смог.</summary>
    public IReadOnlyList<RecoveryProblem> Problems { get; private set; } = [];

    /// <summary>Что осталось на диске: данные человека, которые стирать нельзя.</summary>
    public IReadOnlyList<string> Left => _left;

    /// <summary>С этим удалять нельзя: данные ещё в хранилище или прав на них у человека нет.</summary>
    public static bool Stops(RecoveryProblem problem) =>
        problem.Kind is RecoveryTrouble.Kept or RecoveryTrouble.OtherDisk or RecoveryTrouble.Rights or RecoveryTrouble.SafeRights;

    public SetupResult Run(RemovalWish wish, Action<SetupPart, double> progress, CancellationToken stop)
    {
        Directory.CreateDirectory(FreshInstall.LogFolder);
        SetupResult result;
        using (var log = new ServiceLog(FreshInstall.LogFile))
        {
            log.Write($"удаление, версия {UpdateInstall.Installed()?.ToString() ?? "неизвестна"}, данные {(wish.Data ? "стереть" : "оставить")}, Windows {Environment.OSVersion.Version}");
            result = new StepRunner(
            [
                new(SetupPart.Files, quit),
                new(SetupPart.CheckDriver, Lift),
                new(SetupPart.Driver, _ =>
                {
                    UpdateInstall.Stop();
                    // Окно было открыто, и убирать пункты меню раньше значило бы, что оно вернёт их обратно.
                    if (!forget(wish.Data) || !UpdateInstall.WaitForNoWindows(ForgetLimit))
                        log.Write("следы в профиле убраны не все");
                    FreshInstall.CloseWindows();
                }),
                new(SetupPart.Guard, _ =>
                {
                    ServiceControl.Remove(ServiceNames.Main, ServiceLimit);
                    ServiceControl.Remove(ServiceNames.Guard, ServiceLimit);
                }),
                new(SetupPart.Service, new WinFspDriver(Path.Combine(source, "WinFsp", WinFspDriver.FileName)).Uninstall),
                new(SetupPart.Open, context => Erase(context, wish)),
            ], progress, log.Write, lastCancel: SetupPart.Files).Run(stop);
        }

        // Журнал удаления нужен, только если что-то не вышло.
        if (wish.Data && result.End is SetupEnd.Done or SetupEnd.Reboot && _left.Count == 0)
            Try(() => ProgramFolder.Remove(FreshInstall.LogFolder), _ => { });
        return result;
    }

    private void Lift(SetupContext context)
    {
        recheck(context);
        // Дальше программы держать закрытыми незачем, а возвращать при сбое нельзя: папка может быть не на месте.
        context.Commit();
        Problems = link is null ? [] : link.LiftAsync().GetAwaiter().GetResult()
            ?? throw new SetupException(SetupProblem.Service, "страж не ответил, вернулись ли папки, неизвестно");
        foreach (var problem in Problems)
            context.Log("страж: " + problem);
        if (Problems.Any(Stops))
            throw new SetupException(SetupProblem.FolderKept, "папка не вернулась на место");
        if (link is null && ProgramData.OfThisComputer().Kept() is { Count: > 0 } kept)
            throw new SetupException(SetupProblem.FolderKept, string.Join(", ", kept));
    }

    private void Erase(SetupContext context, RemovalWish wish)
    {
        File.Delete(FreshInstall.Shortcut);
        var data = ProgramData.OfThisComputer();
        Try(data.EraseMounts, context.Log);
        if (wish.Data)
            Try(() => _left.AddRange(data.Erase(wish.Safe)), context.Log);
        else
            Try(() => _left.AddRange(data.Kept()), context.Log);
        context.Progress(0.4);

        // Пускач ждёт нас и сам работает из этой папки. Переименовать работающий файл Windows даёт, а удалить нет.
        var remover = Path.Combine(FreshInstall.Folder, InstallRecord.Remover);
        // А если нас запустил установщик, она просто удалится.
        if (File.Exists(remover) && !Try(() => File.Delete(remover), _ => { }))
            Try(() =>
            {
                var aside = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp", $"pawsoff-{Guid.NewGuid():N}.exe");
                File.Move(remover, aside);
                EraseAtRestart(aside);
            }, context.Log);
        foreach (var folder in new[] { "", ".new", ".old", ".Update" }.Select(end => FreshInstall.Folder + end).Where(Directory.Exists))
        {
            if (Try(() => ProgramFolder.Remove(folder), context.Log))
                continue;
            foreach (var entry in Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories).OrderByDescending(p => p.Length).Append(folder))
                EraseAtRestart(entry);
            context.Log($"{folder}: остальное Windows уберёт при перезагрузке");
        }

        Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\PawsOff", throwOnMissingSubKey: false);
        InstallRecord.Remove();
        restart();
    }

    private static bool Try(Action action, Action<string> log)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            log("не убралось: " + ex.Message);
            return false;
        }
    }

    private static void EraseAtRestart(string path) => MoveFileEx(path, null, 4);

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string from, string? to, int flags);
}
