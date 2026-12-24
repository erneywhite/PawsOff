using System.Diagnostics;
using System.Security.Principal;
using PawsOff.Core.Catalog;
using PawsOff.Protection;

namespace PawsOff.Service;

/// <summary>
/// PawsOff.Service.exe --scan [--disks]: показать, что найдёт сканер у текущего пользователя. Ничего не
/// меняет, файлы с данными входа не открывает.
/// </summary>
public static class ScanCommand
{
    public static int Run(bool disks)
    {
        static string Folder(Environment.SpecialFolder folder) => Environment.GetFolderPath(folder);
        var profile = new ProfileEnvironment
        {
            UserProfile = Folder(Environment.SpecialFolder.UserProfile),
            AppData = Folder(Environment.SpecialFolder.ApplicationData),
            LocalAppData = Folder(Environment.SpecialFolder.LocalApplicationData),
            ProgramFiles = Folder(Environment.SpecialFolder.ProgramFiles),
            ProgramFilesX86 = Folder(Environment.SpecialFolder.ProgramFilesX86),
            ProgramData = Folder(Environment.SpecialFolder.CommonApplicationData),
        };
        using var user = WindowsIdentity.GetCurrent();
        var files = new PhysicalFileSystem();
        var catalog = ProgramCatalog.Load();
        IReadOnlyList<VaultConfig> vaults = [];
        try
        {
            vaults = GuardConfig.Load(Path.Combine(profile.ProgramData, "PawsOff", "guard.json")).Vaults;
        }
        catch (UnauthorizedAccessException)
        {
            // Настройки охраны открыты только службе.
            Console.WriteLine("Какие папки уже под охраной, отсюда не видно: они покажутся чужими ссылками.");
        }

        var clock = Stopwatch.StartNew();
        var result = new ProgramScanner(files, profile, new WindowsSources(user.User!.Value, profile), [.. vaults.Select(v => v.ViewPath)]).Scan(catalog, ProgramCatalog.LoadHarmless());
        Console.WriteLine($"Поиск занял {clock.ElapsedMilliseconds} мс.");
        foreach (var group in result.Found.GroupBy(f => f.Program.Level))
        {
            Console.WriteLine($"\n{group.Key}:");
            foreach (var found in group)
            {
                Console.WriteLine($"  {found.Program.Name}{(found.HasData ? "" : ", данных нет")}{(found.NeedsAnswer ? ", надо спросить" : "")}");
                Console.WriteLine($"    программа: {found.ExePath ?? "не найдена"}");
                foreach (var data in found.Data)
                    Console.WriteLine($"    {data.By}: {data.Path}");
                if (found.Unclear is { } unclear)
                    Console.WriteLine($"    непонятно, сюда ведут настройки или ссылка: {unclear}");
            }
        }

        foreach (var known in new[] { false, true })
            Console.WriteLine($"\n{(known ? "Не вижу смысла" : "Не знаю")}: {string.Join("; ", result.Others.Where(o => o.Known == known).Select(o => o.Name))}");
        if (!disks)
            return 0;

        clock.Restart();
        var folders = 0;
        var known2 = result.Found.SelectMany(f => f.Data).Select(d => d.Path)
            .Concat(vaults.Select(v => v.RealPath)).Append(Folder(Environment.SpecialFolder.Windows)).ToArray();
        var (copies, keys) = new DiskSearch(files, catalog, new PhysicalFileHead()).Run(
            DriveInfo.GetDrives().Where(d => d is { DriveType: DriveType.Fixed or DriveType.Removable, IsReady: true }).Select(d => d.Name),
            known2, new Count(s => folders = s.Folders));
        Console.WriteLine($"\nКопии на дисках, {clock.ElapsedMilliseconds} мс, папок {folders}:");
        foreach (var (program, path) in copies)
            Console.WriteLine($"  {program.Name}: {path}");
        Console.WriteLine("\nКлючи вне .ssh:");
        foreach (var key in keys)
            Console.WriteLine($"  {key.Kind}, {(key.HasPassword switch { true => "с паролем", false => "без пароля", _ => "пароль не виден" })}: {key.Path}");
        return 0;
    }

    private sealed class Count(Action<DiskStep> report) : IProgress<DiskStep>
    {
        public void Report(DiskStep value) => report(value);
    }
}
