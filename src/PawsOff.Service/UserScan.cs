using System.Diagnostics;
using Microsoft.Win32;
using PawsOff.Core.Catalog;
using PawsOff.Protection;

namespace PawsOff.Service;

/// <summary>Поиск программ для вошедшего пользователя: сама служба работает от SYSTEM, и её профиль не тот.</summary>
public static class UserScan
{
    public static ScanResult Run(string sid, WinFspGuard? guard, Action<string> log)
    {
        // Список профилей меняет только администратор, а переменные окружения пользователя кто угодно.
        if (Registry.GetValue($@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{sid}", "ProfileImagePath", null) is not string folder)
            return new([], []);
        var clock = Stopwatch.StartNew();
        var profile = ProfileEnvironment.For(folder);
        var result = new ProgramScanner(new PhysicalFileSystem(), profile, new WindowsSources(sid, profile), guard?.Places)
            .Scan(ProgramCatalog.Load(), ProgramCatalog.LoadHarmless());
        log($"поиск программ: нашёл {result.Found.Count}, остальных {result.Others.Count}, {clock.ElapsedMilliseconds} мс");
        return result;
    }
}
