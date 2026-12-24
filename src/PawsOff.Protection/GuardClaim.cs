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
    /// <returns>null, если просьбе верить нельзя.</returns>
    public static VaultConfig? Check(GuardRequest request, IReadOnlyList<CatalogEntry> catalog, string? profile, IEnumerable<string> closed)
    {
        var place = request.DataPath;
        if (profile is null || !UserProfiles.MayHold(profile, place) || !UserProfiles.MayHold(profile, request.Exe))
            return null;
        if (ProgramId.Find(catalog, request.Id, place) is not { Support: SupportState.Ready, Publisher: { } publisher } entry)
            return null;
        // И наоборот: внутри папки не должно оказаться ничего закрытого, а целый профиль или диск это не данные программы.
        if (Path.GetPathRoot(place) == place || closed.Append(profile).Any(c => DataLocator.Contains(place, c)) || closed.Any(c => DataLocator.Contains(c, place)))
            return null;
        if (!entry.Exe.Any(e => LastName(e).Equals(Path.GetFileName(request.Exe), StringComparison.OrdinalIgnoreCase)))
            return null;
        // Примет у программы нет, остаётся имя папки.
        if (entry.Marks.Count == 0 && !entry.Data.Any(d => LastName(d).Equals(Path.GetFileName(place), StringComparison.OrdinalIgnoreCase)))
            return null;
        return new VaultConfig
        {
            Id = request.Id, Name = entry.Name, Kind = entry.Kind, RealPath = "", ViewPath = place, Exe = request.Exe, Publisher = publisher,
            Masks = [.. ExeMask.For(request.Exe, entry.Exe), .. ExeMask.Helpers(request.Exe, entry.Helpers)], UserSid = request.User, Stage = VaultStage.Taking,
        }.WithRules(catalog);
    }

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
