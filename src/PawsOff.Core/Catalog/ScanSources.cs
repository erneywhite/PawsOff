namespace PawsOff.Core.Catalog;

/// <summary>Строка из списка установленных программ Windows.</summary>
public sealed record InstalledProgram(string Name, string? Publisher, string? Folder, string? Icon);

/// <summary>С чем программу запускают: ярлык, автозапуск или уже работающий процесс.</summary>
public sealed record LaunchCommand(string Exe, IReadOnlyList<string> Arguments);

/// <summary>Что Windows знает о программах этого пользователя.</summary>
public interface IScanSources
{
    IReadOnlyList<InstalledProgram> Installed { get; }
    IReadOnlyList<LaunchCommand> Commands { get; }

    /// <summary>Exe браузеров, которые сами записались в Windows.</summary>
    IReadOnlyList<string> Browsers { get; }

    /// <summary>Поменять этот файл может только администратор.</summary>
    bool IsSafe(string exe) => ExeMask.IsForAll(exe);

    /// <summary>Название из свойств файла.</summary>
    string? ProductName(string exe);

    /// <summary>Ключ начинается с HKCU или HKLM; null, если значения нет.</summary>
    string? RegistryValue(string key, string name);

    /// <summary>Текст файла настроек, где записано место профиля. Для файлов с данными входа не вызывать.</summary>
    string? ReadSettings(string path);

    /// <summary>Издатель из действующей подписи файла; null, если её нет.</summary>
    string? Publisher(string exe);
}

public sealed class NoSources : IScanSources
{
    public IReadOnlyList<InstalledProgram> Installed => [];
    public IReadOnlyList<LaunchCommand> Commands => [];
    public IReadOnlyList<string> Browsers => [];
    public string? ProductName(string exe) => null;
    public string? RegistryValue(string key, string name) => null;
    public string? ReadSettings(string path) => null;
    public string? Publisher(string exe) => null;
}
