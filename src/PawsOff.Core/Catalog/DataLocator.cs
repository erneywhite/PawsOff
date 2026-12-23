namespace PawsOff.Core.Catalog;

/// <summary>Как программе говорят, где держать данные, если не на обычном месте.</summary>
public enum HintKind { Argument, Registry, ProfilesIni, Ini }

/// <param name="Where">Имя параметра, ключ реестра или путь к ini.</param>
/// <param name="Value">Имя значения в реестре; для Ini это «Секция/Имя».</param>
/// <param name="Suffix">Что дописать к найденному пути, чтобы получить папку данных.</param>
public sealed record DataHint(HintKind Kind, string Where, string? Value = null, string? Suffix = null);

/// <summary>Достаёт путь к данным из параметров запуска, реестра и profiles.ini.</summary>
public static class DataLocator
{
    /// <summary>--имя=путь, --имя путь, -имя путь. Регистр не важен.</summary>
    public static string? Argument(IReadOnlyList<string> arguments, string name)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            var argument = arguments[i];
            if (argument.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
                return Clean(argument[(name.Length + 1)..]);
            if (argument.Equals(name, StringComparison.OrdinalIgnoreCase) && i + 1 < arguments.Count)
                return Clean(arguments[i + 1]);
        }

        return null;
    }

    /// <summary>Папки профилей Firefox и Thunderbird. Относительный путь считается от самого profiles.ini.</summary>
    public static IReadOnlyList<string> Profiles(string ini, string iniPath)
    {
        var result = new List<string>();
        string? path = null;
        var relative = true;
        var inProfile = false;

        void Finish()
        {
            if (inProfile && Clean(path?.Replace('/', '\\')) is { } found)
                result.Add(relative ? Path.GetDirectoryName(iniPath) + "\\" + found.TrimStart('\\') : found);
            (path, relative) = (null, true);
        }

        foreach (var raw in ini.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('['))
            {
                Finish();
                // [Install…] повторяет путь профиля по умолчанию, а [General] его не содержит.
                inProfile = line.StartsWith("[Profile", StringComparison.OrdinalIgnoreCase);
            }
            else if (line.StartsWith("Path=", StringComparison.OrdinalIgnoreCase))
            {
                path = line[5..];
            }
            else if (line.StartsWith("IsRelative=", StringComparison.OrdinalIgnoreCase))
            {
                relative = line[11..].Trim() != "0";
            }
        }

        Finish();
        return result;
    }

    /// <summary>Путь из обычного ini. OBS удваивает в нём обратные слэши.</summary>
    public static string? IniPath(string ini, string section, string name)
    {
        var inside = false;
        foreach (var raw in ini.Split('\n'))
        {
            var line = raw.Trim().TrimStart('\uFEFF');
            if (line.StartsWith('['))
                inside = line.Equals($"[{section}]", StringComparison.OrdinalIgnoreCase);
            else if (inside && line.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
                return Clean(line[(name.Length + 1)..].Replace(@"\\", @"\"));
        }

        return null;
    }

    /// <summary>Лежит ли путь внутри папки или совпадает с ней.</summary>
    public static bool Contains(string folder, string path) =>
        path.Equals(folder, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(folder.TrimEnd('\\') + '\\', StringComparison.OrdinalIgnoreCase);

    private static string? Clean(string? path)
    {
        path = path?.Trim().Trim('"').Replace('/', '\\').TrimEnd('\\');
        return string.IsNullOrEmpty(path) ? null : path;
    }
}
