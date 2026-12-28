using System.ComponentModel;
using System.Diagnostics;
using PawsOff.Core;

namespace PawsOff.App;

/// <summary>Показать что-то в Проводнике и узнать, что он показывает сейчас.</summary>
public static class Explorer
{
    public static bool OpenFolder(string path) => Run($"\"{Clean(path)}\"");

    /// <summary>Открыть сейф по его пункту в левой панели: окно подписано так же, как пункт.</summary>
    public static bool OpenSafe() => Run($"shell:::{SidebarLink.Id}");

    /// <summary>Только показать файл: сам он не запускается.</summary>
    public static bool Select(string path) => Run($"/select,\"{Clean(path)}\"");

    /// <summary>
    /// Сколько окон и вкладок Проводника показывают эту папку. Читает он её и сам, например при входе в Windows ради ссылки
    /// в левой панели, а нам нужен человек.
    /// </summary>
    public static async Task<int> CountAsync(string path) => (await Task.Run(Folders)).Count(f => IsSame(f, path));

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
                catch (Exception)
                {
                    // Окно без папки или его как раз закрывают.
                }
            }
        }
        catch (Exception)
        {
            // COM отдаёт ошибки какими угодно типами, а нам важен только ответ. Проводник не запущен или перезапускается.
        }

        return found;
    }

    private static string Clean(string path) => path.Replace("\"", "");

    /// <summary>Через Проводник: если у нас полные права, браузер и параметры Windows их не унаследуют.</summary>
    public static bool OpenAddress(string address) => Run($"\"{Clean(address)}\"");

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
