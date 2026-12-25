using System.Security;
using Microsoft.Win32;

namespace PawsOff.Core;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public static class CloudFolders
{
    /// <summary>Папки OneDrive, Dropbox и других, кто сообщил о них Windows. MEGA и подобные сюда не попадают.</summary>
    public static IReadOnlyList<string> Roots()
    {
        const string path = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager";
        var found = new List<string>();
        try
        {
            using var manager = Registry.LocalMachine.OpenSubKey(path);
            foreach (var provider in manager?.GetSubKeyNames() ?? [])
            {
                using var roots = manager!.OpenSubKey(provider + @"\UserSyncRoots");
                found.AddRange((roots?.GetValueNames() ?? []).Select(n => roots!.GetValue(n) as string).Where(v => !string.IsNullOrEmpty(v)).Select(v => Path.TrimEndingDirectorySeparator(v!)));
            }
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            // Без подсказки обойдёмся: это предупреждение, а не защита.
        }

        return found;
    }
}
