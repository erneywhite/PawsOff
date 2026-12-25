using System.Globalization;
using System.Runtime.InteropServices;

namespace PawsOff.Protection;

/// <summary>Наши файлы в корне сейфа: значок папки и, пока сейф закрыт, ярлык, по которому окно спросит PIN.</summary>
internal sealed class SafeSigns
{
    public const string Icon = "desktop.ini";

    public IReadOnlyDictionary<string, string> Closed { get; private init; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, string> Open { get; private init; } = new Dictionary<string, string>();

    /// <summary>Как называется ярлык. Языка окна страж не знает, берём язык Windows.</summary>
    public static string LinkName { get; } =
        (CultureInfo.InstalledUICulture.TwoLetterISOLanguageName == "ru" ? "Сейф закрыт, открыть" : "Safe is locked, open it") + ".lnk";

    /// <summary>Файлы свои, а не общие с охраной: она рисует такие же в это самое время.</summary>
    /// <param name="directory">Папка, которую читают все, а меняет SYSTEM.</param>
    /// <param name="app">Программа с окном.</param>
    public static SafeSigns Create(string directory, string app)
    {
        var closed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [Icon] = FolderBadge.Create(directory, name: "safe-closed") };
        if (File.Exists(app))
        {
            var link = Path.Combine(directory, "safe-open.lnk");
            WriteLink(link, app);
            closed[LinkName] = link;
        }

        return new()
        {
            Closed = closed,
            Open = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [Icon] = FolderBadge.Create(directory, "PawsOff.BadgeOpen.ico", "safe-open") },
        };
    }

    internal static void WriteLink(string path, string app)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", throwOnError: true)!)!;
        dynamic? link = null;
        try
        {
            link = shell.CreateShortcut(path);
            link.TargetPath = app;
            link.Arguments = "--open-safe";
            link.WorkingDirectory = Path.GetDirectoryName(app);
            link.IconLocation = app + ",0";
            link.Save();
        }
        finally
        {
            if (link is not null)
                Marshal.FinalReleaseComObject(link);
            Marshal.FinalReleaseComObject(shell);
        }
    }
}
