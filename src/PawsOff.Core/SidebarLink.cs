using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using Microsoft.Win32;

namespace PawsOff.Core;

/// <summary>
/// Ссылка на сейф в левой панели Проводника, тем же способом, что у облачных дисков. Лежит в ветке пользователя, и
/// переписать её может любая программа: тогда «Сейф» повёл бы в чужую папку. Поэтому сверяем её всё время.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SidebarLink(string root = "Software")
{
    public const string Id = "{7D2B6A54-0C0E-4E0B-9C1B-5B1F5C6F0A3E}";
    private const string FolderClass = "{0E5AAE11-A475-4c5b-AB00-C66DE400274E}";
    private string Class => $@"{root}\Classes\CLSID\{Id}";
    private string Desktop => $@"{root}\Microsoft\Windows\CurrentVersion\Explorer\Desktop\NameSpace\{Id}";
    private string Hidden => $@"{root}\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel";

    private IEnumerable<(string Key, string Name, object Value, RegistryValueKind Kind)> Wanted(string folder, string name, string icon) =>
    [
        (Class, "", name, RegistryValueKind.String),
        (Class, "System.IsPinnedToNameSpaceTree", 1, RegistryValueKind.DWord),
        (Class, "SortOrderIndex", 0x42, RegistryValueKind.DWord),
        (Class + @"\DefaultIcon", "", icon, RegistryValueKind.String),
        (Class + @"\InProcServer32", "", @"%SystemRoot%\System32\shell32.dll", RegistryValueKind.ExpandString),
        (Class + @"\Instance", "CLSID", FolderClass, RegistryValueKind.String),
        (Class + @"\Instance\InitPropertyBag", "Attributes", 0x11, RegistryValueKind.DWord),
        (Class + @"\Instance\InitPropertyBag", "TargetFolderPath", folder, RegistryValueKind.String),
        (Class + @"\ShellFolder", "FolderValueFlags", 0x28, RegistryValueKind.DWord),
        (Class + @"\ShellFolder", "Attributes", unchecked((int)0xF080004D), RegistryValueKind.DWord),
        // Без этого ссылка появилась бы ещё и значком на рабочем столе.
        (Hidden, Id, 1, RegistryValueKind.DWord),
        // Последним: по этой строке Проводник и находит всё остальное.
        (Desktop, "", name, RegistryValueKind.String),
    ];

    /// <param name="folder">null: сейфа нет, ссылку убрать.</param>
    /// <returns>Что-то поменяли.</returns>
    public bool Sync(string? folder, string name, string icon)
    {
        try
        {
            var changed = folder is null ? Remove() : Write(folder, name, icon);
            if (changed)
                SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
            return changed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            // Обойдёмся без ссылки: сейф открывается и из меню у часов.
            return false;
        }
    }

    private bool Write(string folder, string name, string icon) => Write(Wanted(folder, name, icon));

    internal static bool Write(IEnumerable<(string Key, string Name, object Value, RegistryValueKind Kind)> wanted)
    {
        var changed = false;
        foreach (var (path, value, data, kind) in wanted)
        {
            using var key = Registry.CurrentUser.CreateSubKey(path);
            if (data.Equals(key.GetValue(value, null, RegistryValueOptions.DoNotExpandEnvironmentNames)))
                continue;
            key.SetValue(value, data, kind);
            changed = true;
        }

        return changed;
    }

    private bool Remove()
    {
        using (var known = Registry.CurrentUser.OpenSubKey(Class))
        using (var shown = Registry.CurrentUser.OpenSubKey(Desktop))
        {
            if (known is null && shown is null)
                return false;
        }

        Registry.CurrentUser.DeleteSubKeyTree(Desktop, throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(Class, throwOnMissingSubKey: false);
        using var hidden = Registry.CurrentUser.OpenSubKey(Hidden, writable: true);
        hidden?.DeleteValue(Id, throwOnMissingValue: false);
        return true;
    }

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int change, int flags, IntPtr item, IntPtr other);
}
