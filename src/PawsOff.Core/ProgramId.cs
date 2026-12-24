using System.Security.Cryptography;
using System.Text;
using PawsOff.Core.Catalog;

namespace PawsOff.Core;

/// <summary>Имя карточки: программа из каталога, а у копии к нему дописан хеш её места.</summary>
public static class ProgramId
{
    public static string OfCopy(string id, string place) =>
        $"{id}-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(place.ToUpperInvariant())))[..8]}";

    public static bool IsCopy(string id, string place) => id.LastIndexOf('-') is > 0 and var dash && OfCopy(id[..dash], place) == id;

    /// <summary>Браузер, узнанный по движку: его имя тоже кончается хешем места, но это не копия.</summary>
    public static bool IsFork(string id) => id.StartsWith(BrowserFork.Chromium + "-", StringComparison.Ordinal) || id.StartsWith(BrowserFork.Firefox + "-", StringComparison.Ordinal);

    public static string Base(string id, string place) => IsCopy(id, place) ? id[..id.LastIndexOf('-')] : id;

    public static CatalogEntry? Find(IReadOnlyList<CatalogEntry> catalog, string id, string place) =>
        catalog.FirstOrDefault(e => e.Id == Base(id, place));
}
