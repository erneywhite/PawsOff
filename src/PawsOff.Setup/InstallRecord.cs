using Microsoft.Win32;

namespace PawsOff.Setup;

/// <summary>Строка в «Программах и компонентах». Кнопка «Удалить» там запускает пускач, который лежит рядом с программой.</summary>
public static class InstallRecord
{
    private const string Key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawsOff";
    /// <summary>Тот же пускач, что у установщика, только без файлов внутри.</summary>
    public const string Remover = "Uninstall.exe";

    public static void Write()
    {
        using var key = Registry.LocalMachine.CreateSubKey(Key);
        key.SetValue("DisplayName", "Pawsoff");
        key.SetValue("DisplayVersion", UpdateInstall.Ours.ToString());
        key.SetValue("Publisher", "Erney White");
        key.SetValue("DisplayIcon", FreshInstall.App);
        key.SetValue("InstallLocation", FreshInstall.Folder);
        key.SetValue("UninstallString", $"\"{Path.Combine(FreshInstall.Folder, Remover)}\"");
        key.SetValue("URLInfoAbout", "https://github.com/erneywhite/PawsOff");
        key.SetValue("EstimatedSize", (int)(ProgramFolder.SizeOf(FreshInstall.Folder) >> 10));
        key.SetValue("NoModify", 1);
        key.SetValue("NoRepair", 1);
    }

    public static void Remove() => Registry.LocalMachine.DeleteSubKeyTree(Key, throwOnMissingSubKey: false);
}
