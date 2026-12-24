using System.Security.Cryptography;
using System.Text;
using PawsOff.Core.Catalog;

namespace PawsOff.Core;

/// <summary>Имена лежат в файле выбора, не переименовывать.</summary>
public enum ProgramChoice { Undecided, Guard, Skip }

/// <summary>Программа, которую служба нашла у пользователя, и что он о ней решил.</summary>
/// <param name="Ready">Умею ли я её сторожить уже сейчас.</param>
/// <param name="Copy">Ещё одна копия той же программы со своими данными: в списке её надо отличать.</param>
/// <param name="Unclear">Настройки ведут туда, где данных нет.</param>
/// <param name="Since">Когда решили; null, если не решено или неизвестно.</param>
public sealed record ProgramCard(
    string Id, string Name, ProgramKind Kind, ProtectionLevel Level, bool Ready, bool Copy, string? Publisher,
    string? ExePath, IReadOnlyList<string> Places, string? Unclear, ProgramChoice Choice, DateTimeOffset? Since)
{
    /// <summary>Есть что решать: программа поддержана и данные на месте.</summary>
    public bool CanChoose => Choice != ProgramChoice.Undecided || Ready && Places.Count > 0;
}

/// <param name="Guarded">Состояние охраны на тот же миг: после «не сторожить» программа отсюда исчезает.</param>
public sealed record ProgramList(
    IReadOnlyList<ProgramCard> Programs, IReadOnlyList<OtherProgram> Others, IReadOnlyList<ProtectedProgramState> Guarded);

/// <summary>Что взять под охрану.</summary>
/// <param name="User">SID того, чьи это данные.</param>
public sealed record GuardRequest(string Id, string Name, ProgramKind Kind, string DataPath, string Exe, string Publisher, string User);

/// <summary>Запомненные отказы. Файл лежит в папке службы: иначе вор отметил бы «не сторожить» сам.</summary>
public sealed record ProgramChoices
{
    /// <summary>Ключ: SID пользователя и папка с данными, а не имя программы. Второй копии чужой отказ не достанется.</summary>
    public Dictionary<string, DateTimeOffset> Skipped { get; init; } = [];

    /// <summary>Копии, найденные обходом дисков: обычный поиск в эти папки не заглядывает. Ключ: SID пользователя.</summary>
    public Dictionary<string, List<KnownPlace>> Places { get; init; } = [];
}

/// <param name="Id">Программа из каталога.</param>
public sealed record KnownPlace(string Id, string Path);

/// <summary>Сводит найденные программы с тем, что уже под охраной, и выполняет выбор человека.</summary>
/// <param name="scan">Поиск для пользователя с этим SID, занимает секунды.</param>
/// <param name="recognize">Чьи данные лежат в папке; null, если ничьи или эта папка не того пользователя.</param>
/// <param name="held">Папки, на месте которых сейчас стоит наша ссылка.</param>
public sealed class ProgramRegistry(IGuard guard, string choicesPath, Func<string, ScanResult> scan, Func<IReadOnlyList<string>>? held = null, TimeProvider? time = null,
    Func<string, string, CatalogEntry?>? recognize = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private const int MostPlaces = 200;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, ScanResult> _scans = [];
    private readonly ProgramChoices _choices = SettingsFile.Load<ProgramChoices>(choicesPath);

    /// <param name="fresh">Искать заново, а не отдавать найденное в прошлый раз.</param>
    public ProgramList Get(string user, bool fresh)
    {
        ScanResult? known;
        lock (_gate)
            _scans.TryGetValue(user, out known);
        // Поиск идёт без блокировки: выбор человека не должен его ждать.
        var found = fresh || known is null ? AddPlaces(user, scan(user)) : known;
        lock (_gate)
        {
            _scans[user] = found;
            return Build(user, found);
        }
    }

    /// <summary>Запомнить копии, которые окно нашло на дисках. Чьи они, проверяем сами.</summary>
    public void Learn(string user, IEnumerable<string> paths)
    {
        var known = paths.Take(MostPlaces).Select(p => recognize?.Invoke(user, p) is { } entry ? new KnownPlace(entry.Id, p) : null).OfType<KnownPlace>().ToArray();
        lock (_gate)
        {
            var places = _choices.Places.TryGetValue(user, out var before) ? before : [];
            var added = known.Where(k => !places.Any(p => Same(p.Path, k.Path))).DistinctBy(k => k.Path.ToUpperInvariant()).ToArray();
            if (added.Length == 0)
                return;
            _choices.Places[user] = [.. places.Concat(added).TakeLast(MostPlaces)];
            Save();
        }

        ScanResult? scan;
        lock (_gate)
            _scans.TryGetValue(user, out scan);
        if (scan is null)
            return;
        // Программы заново не ищем: это секунды, а изменились только копии.
        scan = AddPlaces(user, scan);
        lock (_gate)
            _scans[user] = scan;
    }

    private ScanResult AddPlaces(string user, ScanResult scan)
    {
        KnownPlace[] places;
        lock (_gate)
            places = _choices.Places.TryGetValue(user, out var known) ? [.. known] : [];
        if (places.Length == 0)
            return scan;
        var links = held?.Invoke() ?? [];
        var found = scan.Found.ToList();
        foreach (var place in places.Where(p => !found.Any(f => f.Data.Any(d => Same(d.Path, p.Path)))))
        {
            // Под охраной внутрь не заглянуть, а остальные могли с тех пор удалить.
            var entry = links.Any(l => Same(l, place.Path)) ? ProgramCatalog.Load().FirstOrDefault(e => e.Id == place.Id) : recognize?.Invoke(user, place.Path);
            if (entry is null)
                continue;
            var data = new FoundData(place.Path, FoundBy.DiskSearch);
            var index = found.FindIndex(f => f.Program.Id == entry.Id);
            if (index < 0)
                found.Add(new(entry, null, [data]));
            else
                found[index] = found[index] with { Data = [.. found[index].Data, data] };
        }

        return scan with { Found = found };
    }

    /// <summary>Под охрану можно без PIN. Если программа открыта, папка закроется, когда из неё выйдут.</summary>
    public GuardActionResult Guard(string user, string id)
    {
        if (Get(user, fresh: false).Programs.FirstOrDefault(p => p.Id == id) is not { } card)
            return new(false, GuardProblem.Unknown);
        lock (_gate)
        {
            // Папку берём из своего поиска, а не из просьбы окна.
            if (guard.Programs.Any(p => p.Id == id))
                return GuardActionResult.Ok;
            if (!card.Ready || card.Places is not [var place] || card.ExePath is not { } exe || card.Publisher is not { } publisher)
                return new(false, GuardProblem.Unknown);
            var result = guard.Add(new(id, card.Name, card.Kind, place, exe, publisher, user));
            if (result.Success && _choices.Skipped.Remove(Key(user, place)))
                Save();
            return result;
        }
    }

    /// <summary>Перестать сторожить. Вызывать только после верного PIN.</summary>
    public GuardActionResult Skip(string user, IReadOnlyCollection<string> ids)
    {
        var cards = Get(user, fresh: false).Programs.Where(p => ids.Contains(p.Id) && p.CanChoose).ToArray();
        lock (_gate)
        {
            // Сначала выбор на диск: если снять охрану не выйдет, программа останется закрытой, а не забытой.
            foreach (var place in cards.SelectMany(c => c.Places))
                _choices.Skipped[Key(user, place)] = _time.GetUtcNow();
            Save();
            // Пока папка была закрыта, поиск мог её не видеть: старый список тут уже не годится.
            _scans.Remove(user);
            foreach (var card in cards.Where(c => guard.Programs.Any(p => p.Id == c.Id)))
            {
                if (guard.Remove(card.Id) is { Success: false } failed)
                    return failed;
            }

            return cards.Length == 0 ? new(false, GuardProblem.Unknown) : GuardActionResult.Ok;
        }
    }

    private void Save() => SettingsFile.Save(choicesPath, _choices);

    private static string Key(string user, string place) => user + "|" + place.ToUpperInvariant();

    private ProgramList Build(string user, ScanResult found)
    {
        var guarded = guard.Programs;
        var links = held?.Invoke() ?? [];
        var cards = new List<ProgramCard>();
        foreach (var f in found.Found)
        {
            var entry = f.Program;
            // shortcut: папку на место каждой копии умеем ставить только там, где данные лежат папкой, как у Telegram.
            // Остальным, пока их нет в «ready», хватает одной строки.
            if (entry.Support != SupportState.Ready || f.Data.Count == 0)
            {
                cards.Add(new(entry.Id, entry.Name, entry.Kind, entry.Level, entry.Support == SupportState.Ready,
                    f.Data.Count > 0 && f.Data.All(d => d.By == FoundBy.DiskSearch), entry.Publisher,
                    f.ExePath, [.. f.Data.Select(d => d.Path)], f.Unclear, ProgramChoice.Undecided, null));
                continue;
            }

            for (var i = 0; i < f.Data.Count; i++)
            {
                var place = f.Data[i].Path;
                var state = guarded.FirstOrDefault(g => Same(g.DataPath, place));
                var stray = f.Data[i].By == FoundBy.DiskSearch;
                var id = state?.Id ?? (i == 0 && !stray && guarded.All(g => g.Id != entry.Id) ? entry.Id : CopyId(entry.Id, place));
                DateTimeOffset? since = _choices.Skipped.TryGetValue(Key(user, place), out var when) ? when : null;
                var choice = state is not null ? ProgramChoice.Guard : since is not null || links.Any(l => Same(l, place)) ? ProgramChoice.Skip : ProgramChoice.Undecided;
                cards.Add(new(id, entry.Name, entry.Kind, entry.Level, true, i > 0 || stray || IsCopy(id, place), entry.Publisher, ExeFor(f, place), [place],
                    i == 0 ? f.Unclear : null, choice, choice == ProgramChoice.Skip ? since : null));
            }
        }

        // Программу могли удалить или переставить, а папка всё ещё под охраной: из списка она пропасть не должна.
        foreach (var g in guarded.Where(g => cards.All(c => c.Id != g.Id)))
            cards.Add(new(g.Id, g.Name, g.Kind, ProtectionLevel.Must, true, IsCopy(g.Id, g.DataPath), g.ExpectedPublisher, null, [g.DataPath], null, ProgramChoice.Guard, null));
        return new(cards, found.Others, guarded);
    }

    // У копии на другом диске своя программа, она лежит рядом с данными.
    private static string? ExeFor(FoundProgram found, string place)
    {
        var names = found.Program.Exe.Select(e => e[(e.LastIndexOf('\\') + 1)..]).Where(n => !n.Contains('*')).Distinct(StringComparer.OrdinalIgnoreCase);
        for (var folder = Path.GetDirectoryName(place); folder is not null && place.Length - folder.Length < 40; folder = Path.GetDirectoryName(folder))
        {
            if (names.Select(n => Path.Combine(folder, n)).FirstOrDefault(File.Exists) is { } near)
                return near;
        }

        return found.ExePath;
    }

    private static string CopyId(string id, string place) =>
        $"{id}-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(place.ToUpperInvariant())))[..8]}";

    private static bool IsCopy(string id, string place) => id.LastIndexOf('-') is > 0 and var dash && CopyId(id[..dash], place) == id;

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
