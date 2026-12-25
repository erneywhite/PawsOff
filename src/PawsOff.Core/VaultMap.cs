using PawsOff.Core.Catalog;

namespace PawsOff.Core;

/// <summary>Папка под охраной: где её видит программа и где данные лежат на самом деле.</summary>
/// <param name="Linked">На её месте может стоять наша ссылка.</param>
/// <param name="Decoy">Это приманка, данных в ней нет.</param>
/// <param name="Wanted">Ещё сторожим; false, если папка ждёт возвращения на место.</param>
public sealed record VaultPlace(string Id, string View, string Real, string Exe, string User, bool Linked, bool Wanted, bool Decoy = false);

/// <summary>Охрана, которая прячет данные в хранилища.</summary>
public interface IVaultGuard : IGuard
{
    VaultMap Vaults { get; }

    /// <summary>Замороженные сейчас, вместе с теми, кого заморозил прошлый страж.</summary>
    IReadOnlyList<ProcessKey> Frozen => [];

    /// <summary>Какие из программ под охраной сейчас запущены.</summary>
    IReadOnlyList<OpenProgram> Open => [];

    /// <summary>Отвечают ли сами папки. Проверка не ждёт: смотрит, чем кончилась прошлая.</summary>
    bool Answers => true;

    /// <summary>Этот процесс завершил охрану или мешает ей. Успех значит, что он без подписи и заморожен, решает человек.</summary>
    GuardActionResult Accuse(ProcessKey process, DenialReason reason = DenialReason.KilledGuard) => new(false, GuardProblem.Unknown);
}

/// <summary>Запущенная программа, чья папка под охраной.</summary>
public sealed record OpenProgram(string Id, string Name, ProgramKind Kind, IReadOnlyList<int> Pids);

public sealed class VaultMap(IReadOnlyList<VaultPlace> places)
{
    public IReadOnlyList<VaultPlace> All { get; } = places;

    /// <summary>Все папки, на месте которых может стоять наша ссылка, и те, что ещё не вернулись, тоже.</summary>
    public IReadOnlyList<string> Places => [.. All.Where(v => v.Linked).Select(v => v.View)];

    /// <summary>Папки, которых для поиска программ нет.</summary>
    public IReadOnlyList<string> Decoys => [.. All.Where(v => v.Decoy).Select(v => v.View)];

    /// <summary>Где на самом деле файл, который программа видит по этому пути. Себя охрана тоже не пускает.</summary>
    public string RealPath(string path) =>
        All.FirstOrDefault(v => v.Linked && DataLocator.Contains(v.View, path)) is { } found ? found.Real + path[found.View.Length..] : path;

    /// <summary>Чьи папки под охраной: SID пользователя и имена его программ.</summary>
    public ILookup<string, string> Owners => All.Where(v => v.Wanted).ToLookup(v => v.User, v => v.Id);

    /// <summary>Чем запускают то, что под охраной.</summary>
    public IReadOnlyList<string> Exes => [.. All.Where(v => v.Wanted).Select(v => v.Exe)];

    /// <summary>Лежит ли в папке что-нибудь. Пока её не перенесли, смотрим на обычном месте.</summary>
    public bool HasFiles(string id)
    {
        if (All.FirstOrDefault(v => v.Id == id && !v.Decoy) is not { } vault)
            return false;
        try
        {
            return Directory.EnumerateFileSystemEntries(vault.Linked ? vault.Real : vault.View).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
