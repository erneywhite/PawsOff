namespace PawsOff.Core;

/// <summary>Пять признаков кражи, по пальцу на лапе. Порядок как у пальцев слева направо.</summary>
[Flags]
public enum TheftSigns
{
    None = 0,
    Unsigned = 1,
    JustAppeared = 2,
    FromDownloads = 4,
    LoginKey = 8,
    Script = 16,
}

/// <summary>
/// Считает признаки по событию. Они только объясняют отказ человеку: доступ закрыт и без них.
/// </summary>
public static class TheftSignsReader
{
    /// <summary>Сколько файл программы считается только что появившимся.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromHours(1);

    private static readonly HashSet<string> ScriptHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "powershell.exe", "pwsh.exe", "cmd.exe", "wscript.exe", "cscript.exe", "mshta.exe",
        "python.exe", "pythonw.exe", "node.exe",
    };

    // Файлы, с которыми входят в аккаунт. shortcut: список общий для всех программ, свой для каждой
    // понадобится, когда под охрану встанут браузеры и остальной каталог.
    private static readonly HashSet<string> KeyFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "key_datas", "key_data", "Local State", "Login Data", "Cookies", "key4.db", "logins.json",
        "cookies.sqlite", "id_rsa", "id_ed25519", "id_ecdsa",
    };

    public static TheftSigns Read(DenialEvent e)
    {
        var signs = TheftSigns.None;
        if (e.Process.Publisher is null)
            signs |= TheftSigns.Unsigned;
        if (e.Time - e.FirstSeen < Fresh)
            signs |= TheftSigns.JustAppeared;
        if (DropFolder(e.Process.ImagePath) is not null)
            signs |= TheftSigns.FromDownloads;
        if (e.Files.Any(IsLoginKey))
            signs |= TheftSigns.LoginKey;
        if (e.Ancestry.Append(e.Process).Any(p => IsScriptHost(p.ImagePath)))
            signs |= TheftSigns.Script;
        return signs;
    }

    public static int Count(TheftSigns signs) => System.Numerics.BitOperations.PopCount((uint)signs);

    public static bool IsScriptHost(string imagePath) => ScriptHosts.Contains(Name(imagePath));

    public static bool IsLoginKey(string file) =>
        KeyFiles.Contains(Name(file)) || file.Contains(@"\Local Storage\leveldb\", StringComparison.OrdinalIgnoreCase);

    // Подписаны Microsoft, а выполняют то, что им дали.
    private static readonly HashSet<string> Loaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "rundll32.exe", "regsvr32.exe", "dotnet.exe", "msbuild.exe", "installutil.exe", "regasm.exe", "regsvcs.exe",
    };

    /// <summary>Выполняет чужой код: подпись говорит об инструменте, а не о том, что он делает.</summary>
    public static bool IsRunner(string imagePath) => IsScriptHost(imagePath) || Loaders.Contains(Name(imagePath));

    /// <summary>Папка пути, куда попадает скачанное и распакованное: место имени в строке или null.</summary>
    public static Range? DropFolder(string path)
    {
        foreach (var folder in new[] { "Downloads", "Temp" })
        {
            var at = path.IndexOf('\\' + folder + '\\', StringComparison.OrdinalIgnoreCase);
            if (at >= 0)
                return (at + 1)..(at + 1 + folder.Length);
        }

        return null;
    }

    private static string Name(string path) => path[(path.LastIndexOf('\\') + 1)..];
}
