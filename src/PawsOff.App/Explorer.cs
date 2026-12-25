using System.ComponentModel;
using System.Diagnostics;

namespace PawsOff.App;

/// <summary>Показать что-то в Проводнике.</summary>
public static class Explorer
{
    public static bool OpenFolder(string path) => Run($"\"{Clean(path)}\"");

    /// <summary>Только показать файл: сам он не запускается.</summary>
    public static bool Select(string path) => Run($"/select,\"{Clean(path)}\"");

    private static string Clean(string path) => path.Replace("\"", "");

    private static bool Run(string arguments)
    {
        try
        {
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            Process.Start(new ProcessStartInfo(explorer, arguments) { UseShellExecute = false })?.Dispose();
            return true;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }
}
