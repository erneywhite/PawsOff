using System.Text.Json;
using System.Text.Json.Serialization;

namespace PawsOff.Core.Catalog;

/// <summary>Сможет ли охрана уже сейчас защитить программу или это только в планах.</summary>
public enum SupportState { Planned, Ready }

/// <summary>Почему охраны не будет и потом. Новые дописывать в конец.</summary>
public enum NoGuard
{
    /// <summary>Вход лежит в реестре, а мы закрываем папки.</summary>
    Registry,

    /// <summary>На этой Windows программа под охраной не открывается, см. <see cref="CatalogEntry.MinBuild"/>.</summary>
    OldWindows,
}

/// <summary>Насколько программе нужна охрана. Порядок не менять: по нему сортируется список.</summary>
public enum ProtectionLevel { Must, Strong, Optional }

/// <summary>Неподписанный код программы. Менять его может только она сама.</summary>
/// <param name="Folder">Путь от папки exe.</param>
/// <param name="Staging">Папка, откуда обновление переносит сюда новые файлы.</param>
public sealed record CodeFolder(string Folder, string? Staging = null);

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

    /// <summary>Семейство из families.json: общие для движка запреты дописываются к своим.</summary>
    public string? Family { get; init; }

    /// <summary>Узнали по движку, в каталоге этой программы нет.</summary>
    [JsonIgnore]
    public bool IsFork { get; init; }

    /// <summary>Другие программы того же издателя, которым нужны те же данные. Пути от папки exe.</summary>
    public IReadOnlyList<string> Helpers { get; init; } = [];

    /// <summary>«--ключ значение», без которого программа не хранит вход в этой папке.</summary>
    public string? Require { get; init; }

    /// <summary>Параметры, с которыми настоящая программа сама отдаёт данные другим: отладочный порт, журнал с куками.
    /// Имена без черточек.</summary>
    public IReadOnlyList<string> Forbid { get; init; } = [];

    /// <summary>
    /// Базы, которые программа всегда открывает и на чтение, и на запись. Только на чтение их открывают, чтобы скопировать:
    /// адрес «file://» с такой базой браузер молча сохранил бы в «Загрузки».
    /// </summary>
    public IReadOnlyList<string> Databases { get; init; } = [];

    /// <summary>То же самое, но переменными окружения.</summary>
    public IReadOnlyList<string> ForbidEnv { get; init; } = [];

    /// <summary>
    /// Маски имён файлов со входом, если в папке лежит и чужое: VS Code отдаёт её расширениям, а те запускают оттуда свои
    /// программы. Закрыты только эти файлы, остальное открыто как раньше. Маска с «\» в начале только про файлы в самой папке, без вложенных. Пусто: закрыта вся папка.
    /// </summary>
    public IReadOnlyList<string> Secrets { get; init; } = [];

    /// <summary>
    /// Параметр, по которому узнают внутренний процесс программы. Данные открывает только главный, а во внутренних
    /// работают чужие расширения, поэтому им отказываем. Имя без черточек, можно со значением: «имя=значение».
    /// </summary>
    public string? Inner { get; init; }

    /// <summary>Exe от папки программы, которым отказываем молча: они приходят сами, а пускать их нельзя. Звёздочка вместо версии.</summary>
    public IReadOnlyList<string> Quiet { get; init; } = [];

    /// <summary>В папке данных лежат профили, и приметы ищем в каждом. Новый профиль сразу окажется под охраной.</summary>
    public bool ManyProfiles { get; init; }

    /// <summary>Файл в папке данных, где в этом случае лежит вход.</summary>
    public string? LoginFile { get; init; }

    /// <summary>Id программы, на которую эта обновляется. Когда вход есть у новой, данные этой можно стереть.</summary>
    public string? Successor { get; init; }

    /// <summary>Папки, откуда программа берёт плагины и куда может писать любой. Только общие для всех переменные.</summary>
    public IReadOnlyList<string> Plugins { get; init; } = [];

    /// <summary>Скрипты, которые программа исполняет у себя внутри.</summary>
    public CodeFolder? Code { get; init; }

    /// <summary>
    /// Файлы без подписи, которые исполняет настоящий exe, а подменить может кто угодно: код программ на Electron. Пути от
    /// папки exe, первым главный файл. Запоминаем их и сверяем при каждом запуске.
    /// </summary>
    public IReadOnlyList<string> Scripts { get; init; } = [];

    /// <summary>Папки рядом с exe, куда программа докачивает части кода отдельно от обновлений.</summary>
    public IReadOnlyList<string> ScriptParts { get; init; } = [];

    /// <summary>С этой версии exe скриптов без подписи у программы нет. Номер берём из самого exe, он под подписью.</summary>
    public Version? ScriptsUntil { get; init; }

    /// <summary>Файлы и папки с данными входа. %EXEDIR% это папка, где лежит сама программа: так хранит данные portable.</summary>
    public required IReadOnlyList<string> Data { get; init; }

    /// <summary>Как данные могут оказаться в другом месте и где это записано.</summary>
    public IReadOnlyList<DataHint> Hints { get; init; } = [];

    /// <summary>Приметы: что обязательно лежит внутри папки данных. Без них папка не считается найденной.</summary>
    public IReadOnlyList<string> Marks { get; init; } = [];

    /// <summary>Приметы достаточно необычны, чтобы искать по ним копии на всех дисках.</summary>
    public bool Searchable { get; init; }

    public required ProtectionLevel Level { get; init; }
    public required SupportState Support { get; init; }

    /// <summary>
    /// С какой сборки Windows программу можно взять под охрану. Пакетам MSIX до Windows 11 система подменяет пути в AppData, и до
    /// нашего тома они не доходят: программа перестала бы открываться.
    /// </summary>
    public int MinBuild { get; init; }

    /// <summary>null, если программу охраняем или ещё научимся.</summary>
    public NoGuard? Barrier { get; init; }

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

    /// <summary>Когда каталог последний раз проверяли и меняли. Менять вместе с programs.json, её видит человек.</summary>
    public static readonly DateOnly Date = new(2026, 12, 30);

    /// <summary>
    /// Чьи это процессы на самом деле, если пускаем мы их и в чужую папку. Один exe подходит нескольким записям, когда новая
    /// программа читает данные старой; тогда он принадлежит той, у которой своих мест меньше.
    /// </summary>
    /// <returns>null, если это сама программа, или открыто сразу несколько разных.</returns>
    public static string? OpenAs(string id, IEnumerable<string> paths, ProfileEnvironment profile, IReadOnlyList<CatalogEntry> catalog)
    {
        var owners = paths.Select(path => catalog.Where(e => e.Exe.Any(t => profile.Expand(t) is { } mask && ExeMask.Matches(mask, path))).MinBy(e => e.Exe.Count)).Distinct().ToArray();
        return owners is [{ } owner] && owner.Id != id && catalog.FirstOrDefault(e => e.Id == id) is { } own && owner.Exe.All(own.Exe.Contains) ? owner.Name : null;
    }

    public static IReadOnlyList<CatalogEntry> Load() => Load(Environment.OSVersion.Version.Build);

    internal static IReadOnlyList<CatalogEntry> Load(int build)
    {
        var families = LoadFamilies();
        return [.. Read<List<CatalogEntry>>("programs.json").Select(e => build < e.MinBuild ? e with { Support = SupportState.Planned, Barrier = NoGuard.OldWindows } : e).Select(e => families.FirstOrDefault(f => f.Id == e.Family) is not { } family ? e : e with
        {
            Forbid = [.. e.Forbid.Union(family.Forbid)], ForbidEnv = [.. e.ForbidEnv.Union(family.ForbidEnv)], Databases = [.. e.Databases.Union(family.Databases)],
        })];
    }

    /// <summary>Правила для браузеров, которых в каталоге нет, см. <see cref="BrowserFork"/>.</summary>
    public static IReadOnlyList<CatalogEntry> LoadFamilies() => Read<List<CatalogEntry>>("families.json");

    /// <summary>Всё, что можно взять под охрану.</summary>
    public static IReadOnlyList<CatalogEntry> LoadAll() => [.. Load(), .. LoadFamilies()];

    /// <summary>Части названий программ, у которых воровать нечего: драйверы, архиваторы, библиотеки.</summary>
    public static IReadOnlyList<string> LoadHarmless() => Read<List<string>>("harmless.json");

    private static T Read<T>(string name)
    {
        using var stream = typeof(ProgramCatalog).Assembly.GetManifestResourceStream("PawsOff.Core.Catalog." + name)
            ?? throw new InvalidOperationException($"Файл каталога {name} не встроен в сборку.");
        return JsonSerializer.Deserialize<T>(stream, Options)!;
    }
}
