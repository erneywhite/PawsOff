using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace PawsOff.Setup;

/// <summary>WinFsp, без которого папку не закрыть. Установщик его авторов лежит рядом с программой.</summary>
public sealed class WinFspDriver(string package)
{
    public const string FileName = "winfsp-2.2.26323.msi";
    public static readonly Version Ours = new(2, 2, 26323);
    private const string Sha256 = "36CE01F9EEDBBE6842B7FB4BEDC79D7D4F71983E8ACEB6877B46A07B331C7E19";
    private const int Success = 0, AlreadyRunning = 1618, RebootStarted = 1641, RebootNeeded = 3010;

    /// <summary>Какая версия стоит; null, если никакой.</summary>
    public static Version? Installed()
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
        using var key = machine.OpenSubKey(@"SOFTWARE\WinFsp");
        if (key?.GetValue("InstallDir") is not string folder)
            return null;
        var file = Path.Combine(folder, "bin", "winfsp-x64.dll");
        if (!File.Exists(file))
            return null;
        var info = FileVersionInfo.GetVersionInfo(file);
        return new(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
    }

    /// <summary>Ставить не надо, если та же версия или новее: ей могут пользоваться и другие программы.</summary>
    public static bool IsEnough(Version? installed) => installed >= Ours;

    public void Check()
    {
        using var file = File.OpenRead(package);
        if (Convert.ToHexString(SHA256.HashData(file)) != Sha256)
            throw new SetupException(SetupProblem.Driver, "установщик WinFsp повреждён");
    }

    public void Install(SetupContext context)
    {
        var before = Installed();
        context.Log($"WinFsp сейчас: {before?.ToString() ?? "нет"}");
        if (IsEnough(before))
            return;
        // Обновлённый поверх чужого не снимаем: прежнего установщика у нас нет.
        if (before is null)
            context.OnFail("WinFsp", () =>
            {
                Run("/x", context.Log);
                InstallMark.DriverIsOurs = false;
            });
        var code = Run("/i", context.Log);
        // Windows ставит что-то ещё, часто это её же обновление. Немного ждём.
        for (var i = 0; code == AlreadyRunning && i < 12; i++)
        {
            if (context.Stop.WaitHandle.WaitOne(5000))
                context.Stop.ThrowIfCancellationRequested();
            code = Run("/i", context.Log);
        }

        switch (code)
        {
            case Success:
                break;
            case RebootNeeded or RebootStarted:
                context.NeedsReboot = true;
                break;
            case AlreadyRunning:
                throw new SetupException(SetupProblem.Busy, "Windows занята другой установкой", code);
            default:
                throw new SetupException(SetupProblem.Driver, "WinFsp не поставился", code);
        }

        // Удаляя программу, уберём и его, но только если ставили сами.
        if (before is null)
            InstallMark.DriverIsOurs = true;
    }

    /// <summary>Чужой или кому-то ещё нужный не трогаем. Не снялся сам, программу всё равно удаляем: без неё он ничего не делает.</summary>
    public void Uninstall(SetupContext context)
    {
        if (!IsOursAlone(out var neighbour))
        {
            context.Log($"WinFsp остаётся, {(neighbour is null ? "ставили не мы" : "им пользуется " + neighbour)}");
            return;
        }

        if (HasVolumes())
        {
            context.Log("WinFsp остаётся: на нём работает чужой диск");
            return;
        }

        var code = Run("/x", context.Log);
        for (var i = 0; code == AlreadyRunning && i < 12; i++)
        {
            Thread.Sleep(5000);
            code = Run("/x", context.Log);
        }

        context.NeedsReboot |= code is RebootNeeded or RebootStarted;
    }

    // Записи в «Программах» тех, кому он нужен. О службах WinFsp они говорят ему сами, но не все.
    private static readonly string[] Users = ["Cryptomator", "SSHFS", "rclone", "SecureFS"];

    /// <summary>Ставили его мы, версия та же, и никто другой им не пользуется.</summary>
    /// <param name="neighbour">Кто пользуется; null, если его ставили не мы или его нет вовсе.</param>
    public static bool IsOursAlone(out string? neighbour)
    {
        neighbour = null;
        if (!InstallMark.DriverIsOurs || Installed() != Ours)
            return false;
        neighbour = Neighbour();
        return neighbour is null;
    }

    private static string? Neighbour()
    {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var programs = machine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            foreach (var name in programs?.GetSubKeyNames() ?? [])
            {
                using var program = programs!.OpenSubKey(name);
                if (program?.GetValue("DisplayName") is string title && Users.Any(u => title.Contains(u, StringComparison.OrdinalIgnoreCase)))
                    return title;
            }

            // Примеры memfs WinFsp записывает сюда сам.
            using var services = machine.OpenSubKey(@"SOFTWARE\WinFsp\Services");
            if (services?.GetSubKeyNames().FirstOrDefault(n => !n.StartsWith("memfs", StringComparison.OrdinalIgnoreCase)) is { } service)
                return service;
        }

        return null;
    }

    /// <summary>Открыт ли сейчас хоть один диск WinFsp. Спрашивать, когда наши уже закрыты.</summary>
    private static bool HasVolumes()
    {
        // По загруженной библиотеке судить нельзя: Проводник и другие программы подгружают её сами, вместе с сетевыми папками.
        using var key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32).OpenSubKey(@"SOFTWARE\WinFsp");
        var start = new ProcessStartInfo(Path.Combine(key?.GetValue("InstallDir") as string ?? "", "bin", "fsptool-x64.exe"), "lsvol")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        try
        {
            using var process = Process.Start(start)!;
            var volumes = process.StandardOutput.ReadToEndAsync();
            // Не узнали, значит, не трогаем.
            return !process.WaitForExit(10_000) || process.ExitCode != 0 || !string.IsNullOrWhiteSpace(volumes.GetAwaiter().GetResult());
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return true;
        }
    }

    private int Run(string verb, Action<string> log)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe")) { UseShellExecute = false };
        // Без последнего Windows сама закрыла бы программы, которые держат файлы WinFsp, а подгружает их и Проводник, и кто угодно.
        // Теперь занятый файл дождётся перезагрузки.
        foreach (var argument in new[] { verb, package, "/qn", "/norestart", "MSIRESTARTMANAGERCONTROL=Disable" })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        process.WaitForExit();
        log($"msiexec {verb}: код {process.ExitCode}");
        return process.ExitCode;
    }
}

/// <summary>Что надо помнить до удаления программы.</summary>
public static class InstallMark
{
    private const string Key = @"HKEY_LOCAL_MACHINE\SOFTWARE\PawsOff", Driver = "WinFspIsOurs";

    public static bool DriverIsOurs
    {
        get => Registry.GetValue(Key, Driver, null) is 1;
        set => Registry.SetValue(Key, Driver, value ? 1 : 0);
    }
}
