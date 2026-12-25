using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PawsOff.App;

/// <summary>Показать что-то в Проводнике и узнать, что он показывает сейчас.</summary>
public static class Explorer
{
    public static bool OpenFolder(string path) => Run($"\"{Clean(path)}\"");

    /// <summary>Только показать файл: сам он не запускается.</summary>
    public static bool Select(string path) => Run($"/select,\"{Clean(path)}\"");

    /// <summary>
    /// Открыта ли папка в каком-нибудь окне Проводника. Читает он её и сам, например при входе в Windows ради ссылки
    /// в левой панели, а нам нужен человек. Окно узнаёт о переходе чуть позже, чем читает папку, поэтому ждём.
    /// </summary>
    public static async Task<bool> IsShowingAsync(string path)
    {
        for (var i = 0; i < 5; i++)
        {
            await Task.Delay(400);
            if (await Task.Run(Folders) is { } folders && folders.Any(f => IsSame(f, path)))
                return true;
        }

        return false;
    }

    // Зашли по ссылке в панели: вместо пути может быть её номер.
    public static bool IsSame(string shown, string path) =>
        shown.TrimEnd('\\').Equals(path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
        || shown.StartsWith("::", StringComparison.Ordinal) && shown.EndsWith(SidebarLink.Id, StringComparison.OrdinalIgnoreCase);

    private static List<string> Folders()
    {
        var found = new List<string>();
        try
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", throwOnError: true)!)!;
            dynamic windows = shell.Windows();
            for (var i = 0; i < (int)windows.Count; i++)
            {
                try
                {
                    found.Add((string)windows.Item(i).Document.Folder.Self.Path);
                }
                catch (Exception ex) when (ex is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or InvalidCastException)
                {
                    // Окно без папки или его как раз закрывают.
                }
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException)
        {
            // Проводник не запущен или перезапускается.
        }

        return found;
    }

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
