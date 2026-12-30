using System.Text.Json;
using System.Text.Json.Serialization;
using PawsOff.Core;
using PawsOff.Core.Catalog;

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

/// <param name="Home">Папка программы, откуда забрали скрипты.</param>
/// <param name="Real">Где они лежат.</param>
public sealed record CodePlace(string Home, string Real);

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

    /// <summary>См. <see cref="ProgramCode"/>. Каким код был, лежит в <see cref="Modules"/>.</summary>
    public IReadOnlyList<string> Scripts { get; init; } = [];
    public IReadOnlyList<string> ScriptParts { get; init; } = [];
    public Version? ScriptsUntil { get; init; }

    /// <summary>Папки со скриптами программы, см. <see cref="CodeVault"/>; пути от папки exe.</summary>
    public CodeFolder? Code { get; init; }

    /// <summary>Куда они переехали; null, если ещё на месте.</summary>
    public CodePlace? CodeAt { get; init; }

    /// <summary>См. <see cref="LaunchRule"/>.</summary>
    public string? Require { get; init; }
    public IReadOnlyList<string> Forbid { get; init; } = [];
    public IReadOnlyList<string> ForbidEnv { get; init; } = [];
    public IReadOnlyList<string> Databases { get; init; } = [];

    /// <summary>См. <see cref="CatalogEntry.Secrets"/> и <see cref="CatalogEntry.Inner"/>.</summary>
    public IReadOnlyList<string> Secrets { get; init; } = [];
    public string? Inner { get; init; }

    /// <summary>Закрыт ли файл с таким путём от корня тома. Сама папка открыта, когда закрыто не всё.</summary>
    public bool IsSecret(string file) => Secrets.Count == 0 || Secrets.Any(mask =>
        // Путь длиннее корня не годится: папку переименуют, и файл в ней откроется.
        (mask[0] != '\\' || file.LastIndexOf('\\') <= 0)
        && System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(mask.TrimStart('\\'), file.AsSpan(file.LastIndexOf('\\') + 1)));

    /// <summary>Базу открывают только на чтение: сама программа так не делает.</summary>
    public bool IsCopying(string file, uint access) => (access & (0x7 | GuardedVolume.Creating)) == 0x1
        && Databases.Contains(file[(file.LastIndexOf('\\') + 1)..], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Картинка профиля браузера, которую просят только прочитать. Значок кнопки в панели задач Проводник берёт отсюда,
    /// без неё там пустой лист. Входа в ней нет.
    /// </summary>
    public bool IsTaskbarIcon(string file, uint access) => Kind == ProgramKind.Browser && (access & ~Native.ReadOnlyAccess) == 0
        && file.EndsWith(" Profile.ico", StringComparison.OrdinalIgnoreCase) && file.Count(c => c == '\\') == 2;

    public IReadOnlyList<string> Quiet { get; init; } = [];

    /// <summary>Свой помощник, о котором незачем говорить. Имени мало: сверяем и папку, и подпись.</summary>
    public bool IsQuiet(string path, string? publisher) => Publisher is not null && publisher == Publisher
        && Masks.Append(Exe).Any(e => Quiet.Any(q => ExeMask.Matches(Path.GetDirectoryName(e) + '\\' + q, path)));

    public string? LoginFile { get; init; }

    /// <summary>См. <see cref="CatalogEntry.Successor"/>. У копий его нет: новая программа их не читает.</summary>
    public string? Successor { get; init; }

    // Программу переставили «для всех пользователей», и exe теперь в другой папке, а данные те же. Подпись всё равно сверяем.
    // Место в профиле не добавляем: вор положил бы туда настоящий браузер со своими скриптами, а их страж не видит.
    // Копию со своими данными и программы с плагинами или особым запуском это не касается: там важно, кто именно пришёл.
    private IEnumerable<string> Places(CatalogEntry entry) =>
        entry.Id != Id || entry.Plugins.Count > 0 || entry.Require is not null || UserProfiles.Folder(UserSid) is not { } profile ? []
        : entry.Exe.Select(ProfileEnvironment.For(profile).Expand).OfType<string>().Where(e => ExeMask.IsForAll(e) && !e[(e.LastIndexOf('\\') + 1)..].Contains('*'));

    /// <summary>
    /// Браузер переставили в Program Files, а прежнего файла в профиле больше нет. Старое место забываем: иначе туда
    /// можно было бы положить подмену.
    /// </summary>
    public VaultConfig WithoutOldPlace()
    {
        if (Kind != ProgramKind.Browser || Publisher is null || ExeMask.IsForAll(Exe) || File.Exists(Exe))
            return this;
        return Masks.FirstOrDefault(m => !m.Contains('*') && ExeMask.IsForAll(m) && File.Exists(m)) is { } moved
            ? this with { Exe = moved, Masks = [.. Masks.Where(ExeMask.IsForAll)] } : this;
    }

    /// <summary>Хоть одна установка браузера лежит вне Program Files.</summary>
    public bool IsLoose() => Kind == ProgramKind.Browser && Masks.Append(Exe).Any(e => !e.Contains('*') && !ExeMask.IsForAll(e) && File.Exists(e));

    /// <summary>Правила из каталога. Берём их при каждом запуске: в новой версии они могут стать строже.</summary>
    public VaultConfig WithRules(IReadOnlyList<CatalogEntry> catalog)
    {
        // У копии к имени программы дописан хеш места.
        var entry = catalog.FirstOrDefault(e => e.Id == Id) ?? catalog.FirstOrDefault(e => Id.LastIndexOf('-') is > 0 and var dash && e.Id == Id[..dash]);
        return entry is null ? this : this with
        {
            Masks = [.. Masks.Where(m => Kind != ProgramKind.Browser || m.Contains('*') || ExeMask.IsForAll(m)).Concat(Places(entry)).Distinct(StringComparer.OrdinalIgnoreCase)],
            Require = entry.Require, Forbid = entry.Forbid, ForbidEnv = entry.ForbidEnv, Databases = entry.Databases, Secrets = entry.Secrets, Inner = entry.Inner, Quiet = entry.Quiet, LoginFile = entry.LoginFile, Successor = entry.Id == Id ? entry.Successor : null, Code = entry.Code, Scripts = entry.Scripts, ScriptParts = entry.ScriptParts, ScriptsUntil = entry.ScriptsUntil, Plugins = [.. entry.Plugins.Select(Environment.ExpandEnvironmentVariables)],
        };
    }

    /// <summary>Организация из подписи.</summary>
    public string? Publisher { get; init; }

    /// <summary>
    /// Название и исходное имя из сведений о версии. Они внутри подписи, и с ними одну программу издателя не выдать за другую:
    /// подписью OSSign, например, подписаны десятки чужих друг другу проектов. Записываем у форков, у остальных null.
    /// </summary>
    public string? Product { get; init; }

    /// <summary>Программа без подписи: подделать её проще, поэтому это надо указать явно.</summary>
    public bool AllowUnsigned { get; init; }
    public required string UserSid { get; init; }
    public VaultStage Stage { get; init; }
}

public sealed record GuardConfig
{
    public GuardSettings Settings { get; init; } = new();
    public IReadOnlyList<VaultConfig> Vaults { get; init; } = [];
    public DecoyState Decoys { get; init; } = new();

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
        var copy = path + TwinFile.Copy;
        if (!File.Exists(path) && !File.Exists(copy))
            return new GuardConfig();
        try
        {
            return Read(path);
        }
        catch (Exception ex) when (File.Exists(copy) && ex is JsonException or InvalidDataException or IOException)
        {
            return Read(copy);
        }
    }

    private static GuardConfig Read(string path)
    {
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
        // Без этого файла служба не знает, чьи папки у неё в хранилище, и не вернёт их даже по аварийной команде.
        TwinFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(this, Options));
    }
}
