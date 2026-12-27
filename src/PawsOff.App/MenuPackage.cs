using System.Diagnostics;
using System.Runtime.InteropServices;
using PawsOff.Core;

namespace PawsOff.App;

/// <summary>
/// Пакет с пунктом «Убрать в сейф» для нового меню Windows 11 (src/PawsOff.Menu): чужие команды без пакета туда не попадают.
/// Видимостью пункта управляет <see cref="SafeMenu"/>, пакет просто стоит. В Windows 10 хватает старого меню.
/// Ставим сразу, не дожидаясь сейфа: Проводник запоминает список команд при первом правом клике и до перезапуска новых не видит.
/// shortcut: пакет без подписи, Microsoft разрешает такие для проверки; подписать, когда появится сертификат.
/// </summary>
public static class MenuPackage
{
    /// <summary>Номер версии и издатель те же, что в AppxManifest.xml. Меняется пакет, меняем и версию.</summary>
    public const string Name = "PawsOff", Version = "0.1.1.0", Publisher = "e65qs1zp7ebgj";
    private const int FirstWindows11 = 22000;
    private static bool _tried;

    /// <summary>Поставить, если ещё не стоит. Одна попытка на запуск: не вышло, остаётся старое меню.</summary>
    public static void EnsureInBackground()
    {
        if (_tried)
            return;
        _tried = true;
        var folder = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var file = Path.Combine(folder, "PawsOff.msix");
        if (Environment.OSVersion.Version.Build < FirstWindows11 || !File.Exists(file) || !File.Exists(Path.Combine(folder, "PawsOff.Menu.dll")))
            return;
        Task.Run(() =>
        {
            try
            {
                if (!IsInstalled())
                    Run(shell => Arguments(shell, file, folder));
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                Trace.WriteLine(ex);
            }
        });
    }

    /// <summary>Снять у этого человека все версии. У других пользователей пакет останется, но без программы ничего не покажет.</summary>
    public static void Remove()
    {
        try
        {
            foreach (var name in Installed())
                Run(shell => ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command",
                    $"Import-Module {Quote(Path.Combine(shell, @"Modules\Appx\Appx.psd1"))}; Remove-AppxPackage -Package {Quote(name)}"]);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            Trace.WriteLine(ex);
        }
    }

    private static void Run(Func<string, IReadOnlyList<string>> arguments)
    {
        var shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0");
        var start = new ProcessStartInfo(Path.Combine(shell, "powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Environment.SystemDirectory,
        };
        foreach (var argument in arguments(shell))
            start.ArgumentList.Add(argument);
        // Мы с полными правами, а переменные пользователя может поменять любая его программа и подсунуть через них свой код.
        var system = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        start.Environment.Clear();
        start.Environment["SystemRoot"] = start.Environment["windir"] = system;
        start.Environment["SystemDrive"] = Path.GetPathRoot(system)!.TrimEnd('\\');
        start.Environment["PATH"] = Environment.SystemDirectory;
        start.Environment["PSModulePath"] = Path.Combine(shell, "Modules");
        start.Environment["TEMP"] = start.Environment["TMP"] = Path.Combine(system, "Temp");
        using var process = Process.Start(start);
        process?.WaitForExit(TimeSpan.FromMinutes(2));
    }

    public static IReadOnlyList<string> Arguments(string shell, string file, string folder) =>
    [
        "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command",
        $"Import-Module {Quote(Path.Combine(shell, @"Modules\Appx\Appx.psd1"))}; "
        + $"Add-AppxPackage -Path {Quote(file)} -ExternalLocation {Quote(folder)} -AllowUnsigned -ForceUpdateFromAnyVersion",
    ];

    // PowerShell закрывает строку любой из этих кавычек, а в имени папки они разрешены.
    private static string Quote(string text) => "'" + string.Concat(text.Select(c => c is '\'' or '‘' or '’' or '‚' or '‛' ? $"{c}{c}" : c.ToString())) + "'";

    private static bool IsInstalled() => Installed().Contains($"{Name}_{Version}_x64__{Publisher}");

    private static string[] Installed()
    {
        uint count = 0, length = 0;
        const int moreData = 122;
        if (GetPackagesByPackageFamily($"{Name}_{Publisher}", ref count, null, ref length, null) != moreData)
            return [];
        var names = new IntPtr[count];
        var buffer = new char[length];
        return GetPackagesByPackageFamily($"{Name}_{Publisher}", ref count, names, ref length, buffer) == 0
            ? new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries) : [];
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    private static extern int GetPackagesByPackageFamily(string family, ref uint count, [Out] IntPtr[]? names, ref uint length, [Out] char[]? buffer);
}
