using System.Text.Json;
using System.Text.Json.Serialization;

namespace PawsOff.Core.Catalog;

/// <summary>Сможет ли охрана уже сейчас защитить программу или это только в планах.</summary>
public enum SupportState { Planned, Ready }

/// <summary>Одна программа, чьи данные входа воруют стилеры. Пути записаны с переменными профиля.</summary>
public sealed record CatalogEntry
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required ProgramKind Kind { get; init; }

    /// <summary>Поле O= сертификата подписи; null — подтвердить не удалось или подписи нет.</summary>
    public string? Publisher { get; init; }

    public string? PublisherSource { get; init; }

    /// <summary>Возможные пути exe, в порядке предпочтения.</summary>
    public required IReadOnlyList<string> Exe { get; init; }

    /// <summary>Файлы и папки с данными входа.</summary>
    public required IReadOnlyList<string> Data { get; init; }

    public required bool Recommended { get; init; }
    public required SupportState Support { get; init; }

    /// <summary>Издатель или пути данных не подтверждены источником.</summary>
    public required bool Unverified { get; init; }

    public string? Note { get; init; }
    public required string Source { get; init; }
}

/// <summary>Встроенный каталог. Лежит внутри сборки, чтобы его нельзя было подменить файлом на диске.</summary>
public static class ProgramCatalog
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter() },
    };

    public static IReadOnlyList<CatalogEntry> Load()
    {
        using var stream = typeof(ProgramCatalog).Assembly.GetManifestResourceStream("PawsOff.Core.Catalog.programs.json")
            ?? throw new InvalidOperationException("Каталог программ не встроен в сборку.");
        return JsonSerializer.Deserialize<List<CatalogEntry>>(stream, Options)!;
    }
}
