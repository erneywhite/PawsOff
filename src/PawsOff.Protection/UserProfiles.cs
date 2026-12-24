using Microsoft.Win32;
using PawsOff.Core.Catalog;

namespace PawsOff.Protection;

public static class UserProfiles
{
    // Список профилей меняет только администратор, а переменные окружения пользователя кто угодно.
    public static string? Folder(string sid) => sid.Contains('\\') ? null : Registry.GetValue(
        $@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{sid}", "ProfileImagePath", null) as string;

    /// <summary>Путь записан так, как его понимает Windows, лежит на диске и не в профиле другого человека.</summary>
    /// <param name="own">Папка профиля того, чьи это данные.</param>
    public static bool MayHold(string own, string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) || Path.GetFullPath(path) != path)
            return false;
        var profiles = Path.GetDirectoryName(own)!;
        return !DataLocator.Contains(profiles, path) || DataLocator.Contains(own, path) || DataLocator.Contains(Path.Combine(profiles, "Public"), path);
    }
}
