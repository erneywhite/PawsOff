using System.Runtime.InteropServices;

namespace PawsOff.Protection;

/// <summary>Наши файлы в корне сейфа: значок папки и, пока сейф закрыт, ярлык, по которому окно спросит PIN.</summary>
internal sealed class SafeSigns
{
    public const string Icon = "desktop.ini", IconFile = "PawsOff.Safe.ico";

    public IReadOnlyDictionary<string, string> Closed { get; private init; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, string> Open { get; private init; } = new Dictionary<string, string>();

    /// <summary>Как называется ярлык внутри закрытого сейфа. Языка мы можем и не знать, тогда смотрим, как назвали папку.</summary>
    public static string LinkName(string view, bool? russian = null) =>
        (russian ?? Path.GetFileName(view).Any(c => c is >= 'А' and <= 'я') ? "Сейф" : "Safe") + ".lnk";

    /// <summary>Файлы свои, а не общие с охраной: она рисует такие же в это самое время.</summary>
    /// <param name="directory">Папка, которую читают все, а меняет SYSTEM.</param>
    /// <param name="app">Программа с окном.</param>
    /// <param name="view">Папка сейфа, которую видит человек.</param>
    /// <param name="russian">Язык Windows у этого человека.</param>
    public static SafeSigns Create(string directory, string app, string view, bool? russian = null)
    {
        var closed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [Icon] = FolderBadge.Create(directory, name: "safe-closed") };
        if (File.Exists(app))
        {
            var link = Path.Combine(directory, "safe-open.lnk");
            WriteLink(link, app);
            closed[LinkName(view, russian)] = link;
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
            var icon = Path.Combine(Path.GetDirectoryName(app)!, IconFile);
            link.IconLocation = (File.Exists(icon) ? icon : app) + ",0";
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
