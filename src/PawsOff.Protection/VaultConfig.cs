using System.Text.Json;
using System.Text.Json.Serialization;
using PawsOff.Core;

namespace PawsOff.Protection;

/// <summary>
/// На каком шаге папка. Пишется в настройки до самого шага: если службу убьют посередине, она продолжит с него.
/// Имена лежат в файле, не переименовывать.
/// </summary>
public enum VaultStage
{
    Guarded,
    /// <summary>Решили сторожить, данные ещё на старом месте.</summary>
    Taking,
    /// <summary>Решили не сторожить: пускаю всех и жду, когда программу закроют, чтобы вернуть папку.</summary>
    Releasing,
}

/// <summary>Одна охраняемая папка. Файл с настройками лежит там, куда пишет только SYSTEM.</summary>
public sealed record VaultConfig
{
    /// <summary>Имя папки внутри хранилища: латинские буквы, цифры, дефис.</summary>
    public required string Id { get; init; }
    public required string Name { get; init; }
    public ProgramKind Kind { get; init; } = ProgramKind.Other;

    /// <summary>Где данные на самом деле.</summary>
    public required string RealPath { get; init; }

    /// <summary>Где их ищет программа: здесь стоит ссылка на том.</summary>
    public required string ViewPath { get; init; }
    public required string Exe { get; init; }

    /// <summary>Та же программа в папках других версий, со звёздочкой вместо номера, и её помощники.</summary>
    public IReadOnlyList<string> Masks { get; init; } = [];

    /// <summary>Папки, откуда программа берёт плагины, и плагины без подписи, которые человек признал своими.</summary>
    public IReadOnlyList<string> Plugins { get; init; } = [];
    public IReadOnlyList<KnownModule> Modules { get; init; } = [];

    /// <summary>Организация из подписи.</summary>
    public string? Publisher { get; init; }

    /// <summary>Программа без подписи: подделать её проще, поэтому это надо указать явно.</summary>
    public bool AllowUnsigned { get; init; }
    public required string UserSid { get; init; }
    public VaultStage Stage { get; init; }
}

public sealed record GuardConfig
{
    public GuardSettings Settings { get; init; } = new();
    public IReadOnlyList<VaultConfig> Vaults { get; init; } = [];

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>
    /// Испорченный файл — ошибка, а не пустой список: молча остаться без охраны хуже, чем не запуститься.
    /// </summary>
    public static GuardConfig Load(string path)
    {
        if (!File.Exists(path))
            return new GuardConfig();
        var config = JsonSerializer.Deserialize<GuardConfig>(File.ReadAllBytes(path), Options)
                     ?? throw new InvalidDataException("Пустой файл настроек охраны.");
        foreach (var vault in config.Vaults)
        {
            if (vault.Id.Length == 0 || !vault.Id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
                throw new InvalidDataException($"Недопустимое имя хранилища: {vault.Id}");
            if (vault.Publisher is null && !vault.AllowUnsigned)
                throw new InvalidDataException($"Не указан издатель программы: {vault.Id}");
            // Маска без подписи пустила бы любой файл с подходящим именем.
            if (vault.Masks.Count > 0 && vault.Publisher is null || !vault.Masks.All(Path.IsPathFullyQualified))
                throw new InvalidDataException($"Недопустимые маски программы: {vault.Id}");
            if (!Path.IsPathFullyQualified(vault.RealPath) || !Path.IsPathFullyQualified(vault.ViewPath) || !Path.IsPathFullyQualified(vault.Exe))
                throw new InvalidDataException($"Нужны полные пути: {vault.Id}");
        }

        if (config.Vaults.Select(v => v.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != config.Vaults.Count)
            throw new InvalidDataException("Имена хранилищ повторяются.");
        return config;
    }

    public void Save(string path)
    {
        File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(this, Options));
        File.Move(path + ".tmp", path, overwrite: true);
    }
}
