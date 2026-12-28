using System.ComponentModel;
using PawsOff.Hosting;

namespace PawsOff.Setup;

/// <summary>Служба Windows, какой она должна быть.</summary>
public sealed record ProgramService(string Name, string Title, string Exe, string? DependsOn)
{
    public void Create() => ServiceControl.Create(Name, Title, Exe, DependsOn);

    /// <summary>Завести, если пропала, иначе записать заново всё, от чего она не запустилась бы.</summary>
    public void Restore()
    {
        if (ServiceControl.Exists(Name))
            ServiceControl.Restore(Name, Exe, DependsOn);
        else
            Create();
    }
}

public static class ProgramServices
{
    public static ProgramService Guard { get; } = new(ServiceNames.Guard, "Pawsoff Guard", UpdateInstall.GuardExe, null);
    public static ProgramService Main { get; } = new(ServiceNames.Main, "Pawsoff", Path.Combine(FreshInstall.Folder, "PawsOff.Service.exe"), ServiceNames.Guard);

    /// <summary>В порядке запуска.</summary>
    public static IReadOnlyList<ProgramService> All { get; } = [Guard, Main];
}

public enum FaultKind { FileMissing, FileChanged, FileExtra, ServiceMissing, ServiceStopped, Driver,
    /// <summary>Не работает и снята с автозапуска: так бывает после аварийной команды.</summary>
    ServiceOff }

/// <param name="What">Файл относительно папки программы или имя службы.</param>
public sealed record SetupFault(FaultKind Kind, string What);

/// <summary>Сверить установленную программу с той, что в установщике. Только смотрит, ничего не меняет.</summary>
public static class SetupCheck
{
    /// <summary>Хеши файлов программы, пишет build-setup.ps1.</summary>
    public const string ListName = "files.sha256";

    /// <param name="source">Распакованный установщик; null, если сверяем со списком, который лежит рядом с программой.</param>
    public static IReadOnlyList<SetupFault> Run(string? source)
    {
        List<SetupFault> faults = [.. source is null ? Listed(FreshInstall.Folder) : Files(source, FreshInstall.Folder)];
        foreach (var service in ProgramServices.All)
        {
            if (!ServiceControl.Exists(service.Name))
                faults.Add(new(FaultKind.ServiceMissing, service.Name));
            else if (!ServiceRecovery.StartsItself(service.Name))
                faults.Add(new(FaultKind.ServiceOff, service.Name));
            else if (!ServiceControl.IsRunning(service.Name))
                faults.Add(new(FaultKind.ServiceStopped, service.Name));
            else if (service == ProgramServices.Guard && !Answers())
                faults.Add(new(FaultKind.ServiceStopped, service.Name));
        }

        if (!WinFspDriver.IsEnough(WinFspDriver.Installed()))
            faults.Add(new(FaultKind.Driver, "WinFsp"));
        return faults;
    }

    // Зависшую службу Windows считает работающей, поэтому здороваемся со стражем сами. Обычная учётка не увидит, чей это
    // процесс, и канал ей показался бы чужим: там верим Windows.
    private static bool Answers()
    {
        if (!Environment.IsPrivilegedProcess)
            return true;
        using var link = GuardLink.ConnectAsync(UpdateInstall.GuardExe, TimeSpan.FromSeconds(8)).GetAwaiter().GetResult();
        return link is not null;
    }

    /// <summary>Чем папка программы отличается от распакованной.</summary>
    public static IReadOnlyList<SetupFault> Files(string source, string target)
    {
        static HashSet<string> List(string folder) => Directory.Exists(folder)
            ? new(Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f)), StringComparer.OrdinalIgnoreCase) : [];
        var (ours, theirs) = (List(source), List(target));
        return
        [
            .. ours.Where(f => !theirs.Contains(f)).Order().Select(f => new SetupFault(FaultKind.FileMissing, f)),
            .. ours.Where(theirs.Contains).AsParallel().AsOrdered().Where(f => !Same(Path.Combine(source, f), Path.Combine(target, f))).Select(f => new SetupFault(FaultKind.FileChanged, f)),
            .. theirs.Where(f => !ours.Contains(f)).Order().Select(f => new SetupFault(FaultKind.FileExtra, f)),
        ];
    }

    /// <summary>
    /// Чем папка отличается от списка в ней самой. Ловит поломки, а не взлом: кто может подменить файл, подменит и список.
    /// Поэтому и подписи у списка нет.
    /// </summary>
    public static IReadOnlyList<SetupFault> Listed(string folder)
    {
        string[] lines;
        try
        {
            lines = File.ReadAllLines(Path.Combine(folder, ListName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [new(FaultKind.FileMissing, ListName)];
        }

        // Строка: хеш, два пробела, путь.
        var list = lines.Where(l => l.Length > 66).ToDictionary(l => l[66..], l => l[..64], StringComparer.OrdinalIgnoreCase);
        // Обрезанный список сошёлся бы с чем угодно.
        if (lines is not [.., "end"] || list.Count != lines.Length - 1)
            return [new(FaultKind.FileChanged, ListName)];
        var here = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return
        [
            .. list.Keys.Where(f => !here.Contains(f)).Order().Select(f => new SetupFault(FaultKind.FileMissing, f)),
            .. list.Where(p => here.Contains(p.Key)).AsParallel().AsOrdered().Where(p => HashOf(Path.Combine(folder, p.Key)) != p.Value).Select(p => new SetupFault(FaultKind.FileChanged, p.Key)),
            .. here.Where(f => !list.ContainsKey(f) && !f.Equals(ListName, StringComparison.OrdinalIgnoreCase)).Order().Select(f => new SetupFault(FaultKind.FileExtra, f)),
        ];
    }

    private static string? HashOf(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool Same(string left, string right)
    {
        try
        {
            using var a = new FileStream(left, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var b = new FileStream(right, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return a.Length == b.Length && System.Security.Cryptography.SHA256.HashData(a).AsSpan().SequenceEqual(System.Security.Cryptography.SHA256.HashData(b));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Не прочитать: диск сбоит или антивирус не даёт. Программе он тоже не прочитается.
            return false;
        }
    }
}
