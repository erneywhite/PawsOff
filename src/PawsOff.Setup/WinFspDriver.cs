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

    private int Run(string verb, Action<string> log)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe")) { UseShellExecute = false };
        foreach (var argument in new[] { verb, package, "/qn", "/norestart" })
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
