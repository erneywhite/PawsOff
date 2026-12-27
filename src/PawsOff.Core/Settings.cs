using System.Text.Json;
using System.Text.Json.Serialization;

namespace PawsOff.Core;

/// <summary>
/// Настройки охраны. Приложению они отдаются только на чтение: менять их по каналу без PIN нельзя,
/// иначе чужая программа выключит защиту.
/// </summary>
public sealed record GuardSettings
{
    /// <summary>Только записывать, кто ходит к данным, без запрета.</summary>
    public bool ObservationMode { get; init; }

    public bool FreezeUnsignedPrograms { get; init; } = true;

    /// <summary>Кому отказывать без записи в алерт: Проводник, индексатор и похожие.</summary>
    public IReadOnlyList<string> SilentDeny { get; init; } = [];
}

/// <summary>Настройки приложения текущего пользователя. Файл может править любая его программа, поэтому null в нём не беда.</summary>
public sealed record AppSettings
{
    /// <summary>"auto", "ru" или "en".</summary>
    public string Language { get; init => field = value ?? "auto"; } = "auto";

    /// <summary>"dark", "light" или "auto".</summary>
    public string Theme { get; init => field = value ?? "dark"; } = "dark";

    public bool TrayBalloons { get; init; } = true;

    /// <summary>О чьих отказах не сообщать. На сам отказ и на журнал не влияет.</summary>
    public IReadOnlyList<MutedProgram> Muted { get; init => field = [.. (value ?? []).Where(m => m?.Path is not null)]; } = [];

    /// <summary>В ярлыках Discord стоит мой параметр. Снимут охрану без окна, уберу его при следующем запуске.</summary>
    public bool PhoenixKey { get; init; }

    /// <summary>О какой проверке сейфа после аварии уже рассказали. Проходит она до входа в Windows, когда окна ещё нет.</summary>
    public DateTimeOffset? SafeCheckTold { get; init; }

    /// <summary>Раз в день спрашивать GitHub о новой версии.</summary>
    public bool CheckUpdates { get; init; } = true;

    /// <summary>О какой версии уже сообщили.</summary>
    public string? UpdateTold { get; init; }

    /// <summary>Уже объяснили, что удалённое после «Убрать в сейф» иногда можно восстановить.</summary>
    public bool SafeMoveTold { get; init; }
}

/// <summary>По имени нельзя: им назовётся кто угодно.</summary>
public sealed record MutedProgram(string Path, string? Publisher)
{
    public bool Same(MutedProgram other) =>
        string.Equals(Path, other.Path, StringComparison.OrdinalIgnoreCase) && Publisher == other.Publisher;
}

/// <summary>Чтение и запись настроек в JSON. Испорченный файл даёт настройки по умолчанию.</summary>
public static class SettingsFile
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <param name="most">Больше этого не читаем: так много своих настроек не бывает.</param>
    public static T Load<T>(string path, long most = long.MaxValue) where T : new()
    {
        try
        {
            return new FileInfo(path) is { Exists: true } file && file.Length <= most
                ? JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), Options) ?? new T()
                : new T();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new T();
        }
    }

    public static void Save<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(value, Options));
        File.Move(temp, path, overwrite: true);
    }
}
