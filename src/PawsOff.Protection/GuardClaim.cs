using PawsOff.Core;
using PawsOff.Core.Catalog;

namespace PawsOff.Protection;

/// <summary>
/// Просьба взять папку под охрану приходит от службы, и верить ей на слово нельзя: взломанная служба назвала бы своей
/// любую папку и сама выбрала, кого в неё пускать. Издателя, помощников и правила берём из встроенного каталога.
/// </summary>
public static class GuardClaim
{
    /// <param name="profile">Папка профиля того, чьи это данные; null, если такого пользователя нет.</param>
    /// <param name="closed">Папки, которые под охрану не берём: Windows, наши собственные и уже закрытые.</param>
    /// <param name="fork">Что за браузер лежит в этом exe; null, если не браузер.</param>
    /// <returns>null, если просьбе верить нельзя. Без издателя, если его надо взять из подписи.</returns>
    public static VaultConfig? Check(GuardRequest request, IReadOnlyList<CatalogEntry> catalog, string? profile, IEnumerable<string> closed, Func<string, Fork?>? fork = null, Func<string, string?>? name = null)
    {
        var place = request.DataPath;
        if (profile is null || !UserProfiles.MayHold(profile, place) || !UserProfiles.MayHold(profile, request.Exe))
            return null;
        if (ProgramId.Find(catalog, request.Id, place) is not { Support: SupportState.Ready } entry)
            return null;
        var isFork = ProgramId.IsFork(request.Id);
        if (!isFork && entry.Publisher is null)
            return null;
        // И наоборот: внутри папки не должно оказаться ничего закрытого, а целый профиль или диск это не данные программы.
        if (Path.GetPathRoot(place) == place || closed.Append(profile).Any(c => DataLocator.Contains(place, c)) || closed.Any(c => DataLocator.Contains(c, place)))
            return null;
        if (isFork)
        {
            // Место выводим сами из exe: иначе своему подписанному браузеру отдали бы профиль чужого.
            var environment = ProfileEnvironment.For(profile);
            if (request.Id != ProgramId.OfCopy(entry.Id, place) || fork?.Invoke(request.Exe) is not { } found || found.Family != entry.Id
                || !found.Places.Contains(place, StringComparer.OrdinalIgnoreCase) || BrowserFork.IsTaken(place, catalog.Where(e => e.Exe.Count > 0), environment))
                return null;
            return new VaultConfig
            {
                Id = request.Id, Name = BrowserFork.NameOf(request.Exe, name?.Invoke(request.Exe), catalog), Kind = entry.Kind, RealPath = "", ViewPath = place,
                Exe = request.Exe, UserSid = request.User, Stage = VaultStage.Taking,
            }.WithRules(catalog);
        }

        if (!entry.Exe.Any(e => LastName(e).Equals(Path.GetFileName(request.Exe), StringComparison.OrdinalIgnoreCase)))
            return null;
        // Примет у программы нет, остаётся имя папки.
        if (entry.Marks.Count == 0 && !entry.Data.Any(d => LastName(d).Equals(Path.GetFileName(place), StringComparison.OrdinalIgnoreCase)))
            return null;
        return new VaultConfig
        {
            Id = request.Id, Name = entry.Name, Kind = entry.Kind, RealPath = "", ViewPath = place, Exe = request.Exe, Publisher = entry.Publisher,
            Masks = [.. ExeMask.For(request.Exe, entry.Exe), .. ExeMask.Helpers(request.Exe, entry.Helpers)], UserSid = request.User, Stage = VaultStage.Taking,
        }.WithRules(catalog);
    }

    /// <summary>Издателя форка берём из подписи в тот миг, когда человек включил охрану.</summary>
    /// <param name="unsigned">Подписи точно нет, а не «проверить не вышло».</param>
    /// <param name="safe">Поменять этот файл может только администратор.</param>
    /// <returns>null, если отличить настоящий файл от подделки будет нечем.</returns>
    public static VaultConfig? Sign(VaultConfig rules, string? publisher, bool unsigned, bool safe, string? product, string profile) =>
        publisher is not null ? rules with { Publisher = publisher, Product = product, Masks = BrowserFork.SamePlaces(rules.Exe, ProfileEnvironment.For(profile)) }
        : unsigned && safe ? rules with { AllowUnsigned = true } : null;

    /// <summary>В папке лежит то, по чему узнают данные этой программы.</summary>
    public static bool HasMarks(CatalogEntry entry, string place)
    {
        bool Has(string folder) => entry.Marks.All(m => Path.Exists(Path.Combine(folder, m)));
        return Has(place) || entry.ManyProfiles && Directory.Exists(place)
            && entry.Data.Any(d => LastName(d).Equals(Path.GetFileName(place), StringComparison.OrdinalIgnoreCase))
            && Directory.EnumerateDirectories(place).Any(Has);
    }

    private static string LastName(string path) => path[(path.LastIndexOf('\\') + 1)..];
}
