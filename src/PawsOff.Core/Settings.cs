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

/// <summary>Настройки приложения текущего пользователя.</summary>
public sealed record AppSettings
{
    /// <summary>"auto", "ru" или "en".</summary>
    public string Language { get; init; } = "auto";

    /// <summary>"dark", "light" или "auto".</summary>
    public string Theme { get; init; } = "dark";

    public bool TrayBalloons { get; init; } = true;
}

/// <summary>Чтение и запись настроек в JSON. Испорченный файл даёт настройки по умолчанию.</summary>
public static class SettingsFile
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static T Load<T>(string path) where T : new()
    {
        try
        {
            return File.Exists(path)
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
