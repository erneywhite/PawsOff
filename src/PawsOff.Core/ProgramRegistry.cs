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

    /// <summary>Программа сменила папку, я взял новую под охрану сам и жду, что скажет человек.</summary>
    public DataMove? Move { get; init; }

    /// <summary>В каталоге такой нет, узнали по движку.</summary>
    public bool IsFork => ProgramId.IsFork(Id);

    /// <summary>Сторожить не можем: подписи нет, а файлы может подменить кто угодно.</summary>
    public bool NoSignature => IsFork && !Ready && Rivals.Count == 0;

    /// <summary>Exe разных издателей, которые считают эту папку своей. Кого пускать, не ясно.</summary>
    public IReadOnlyList<string> Rivals { get; init; } = [];

    /// <summary>Почему не сможем сторожить и потом; null, если дело не в этом.</summary>
    public NoGuard? Barrier { get; init; }
}

/// <param name="Id">Карточка нового места.</param>
/// <param name="Left">В прежней папке данные ещё есть: программа могла и не переехать, а завести вторые.</param>
public sealed record DataMove(string Id, string From, string To, DateTimeOffset Found, bool Left);

/// <param name="Guarded">Состояние охраны на тот же миг: после «не сторожить» программа отсюда исчезает.</param>
public sealed record ProgramList(
    IReadOnlyList<ProgramCard> Programs, IReadOnlyList<OtherProgram> Others, IReadOnlyList<ProtectedProgramState> Guarded);

/// <summary>Что взять под охрану. Издателя и правила страж берёт из каталога сам.</summary>
/// <param name="User">SID того, чьи это данные.</param>
public sealed record GuardRequest(string Id, string DataPath, string Exe, string User);

/// <summary>Запомненные отказы. Файл лежит в папке службы: иначе вор отметил бы «не сторожить» сам.</summary>
public sealed record ProgramChoices
{
    /// <summary>Ключ: SID пользователя и папка с данными, а не имя программы. Второй копии чужой отказ не достанется.</summary>
    public Dictionary<string, DateTimeOffset> Skipped { get; init; } = [];

    /// <summary>Копии, найденные обходом дисков: обычный поиск в эти папки не заглядывает. Ключ: SID пользователя.</summary>
    public Dictionary<string, List<KnownPlace>> Places { get; init; } = [];

    /// <summary>Папки, которые человеку уже показывали. Всё, чего тут нет, появилось позже. Ключ: SID пользователя.</summary>
    public Dictionary<string, List<string>> Seen { get; init; } = [];

    /// <summary>Переезды, о которых человек ещё не ответил. Ключ: SID пользователя.</summary>
    public Dictionary<string, List<DataMove>> Moves { get; init; } = [];
}

/// <param name="Id">Программа из каталога.</param>
public sealed record KnownPlace(string Id, string Path);

/// <summary>Сводит найденные программы с тем, что уже под охраной, и выполняет выбор человека.</summary>
/// <param name="scan">Поиск для пользователя с этим SID, занимает секунды.</param>
/// <param name="recognize">Чьи данные лежат в папке; null, если ничьи или эта папка не того пользователя.</param>
/// <param name="held">Папки, на месте которых сейчас стоит наша ссылка.</param>
/// <param name="hasData">Остались ли данные в папке, которую сторожим под этим именем.</param>
public sealed class ProgramRegistry(IGuard guard, string choicesPath, Func<string, ScanResult> scan, Func<IReadOnlyList<string>>? held = null, TimeProvider? time = null,
    Func<string, string, CatalogEntry?>? recognize = null, Func<string, bool>? hasData = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private const int MostPlaces = 200;

    /// <summary>Перепроверка нашла у пользователя новое. Его SID.</summary>
    public event Action<string>? Changed;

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

    /// <summary>
    /// Поискать заново и закрыть папку, в которую переехала охраняемая программа. Человека спросим после: пока
    /// он думает, данные были бы открыты.
    /// </summary>
    /// <param name="own">Что под охраной у этого пользователя: чужая папка о его переезде не говорит.</param>
    public void Check(string user, IReadOnlyCollection<string> own)
    {
        var cards = Get(user, fresh: true).Programs;
        ProgramCard[] fresh;
        lock (_gate)
        {
            // Первый раз сравнивать не с чем: всё, что нашлось, видно на вкладке «Программы».
            var first = !_choices.Seen.ContainsKey(user);
            fresh = first ? [] : [.. cards.Where(c => c.CanChoose && c.Choice == ProgramChoice.Undecided && c.Places.Any(p => !IsSeen(user, p)))];
            if (first)
                Remember(user, cards);
        }

        foreach (var card in fresh)
            Take(user, card, own);
        if (fresh.Length > 0)
            Changed?.Invoke(user);
    }

    private void Take(string user, ProgramCard card, IReadOnlyCollection<string> own)
    {
        var place = card.Places[0];
        var program = ProgramId.Base(card.Id, place);
        var before = guard.Programs.Where(g => own.Contains(g.Id) && ProgramId.Base(g.Id, g.DataPath) == program).OrderBy(g => g.Id.Length).FirstOrDefault();
        lock (_gate)
        {
            Remember(user, [card]);
            // Копию с дисков программа не открывала. Чужой профиль и папку без примет recognize не признает.
            // У семейства форков имя общее, а программы разные: Waterfox в LibreWolf не переезжает.
            if (before is null || card.IsFork || card.Places.Count != 1 || IsFromDrives(user, place) || recognize is not null && recognize(user, place)?.Id != program)
                return;
            // На один вопрос за раз: иначе подставными папками можно завалить человека алертами.
            var moves = Moves(user);
            if (moves.Any(m => ProgramId.Base(m.Id, m.To) == program))
                return;
            // Вопрос записываем раньше охраны: закрыть папку и промолчать нельзя.
            _choices.Moves[user] = [.. moves, new(card.Id, before.DataPath, place, _time.GetUtcNow(), hasData?.Invoke(before.Id) ?? true)];
            Save();
        }

        if (Add(user, card.Id) is { Success: true })
            return;
        // Не вышло: программа остаётся нерешённой, и об этом говорит шапка.
        lock (_gate)
            Forget(user, [card.Id]);
    }

    /// <summary>Человек согласен сторожить на новом месте.</summary>
    public void KeepMove(string user, string id)
    {
        lock (_gate)
            Forget(user, [id]);
    }

    private List<DataMove> Moves(string user) => _choices.Moves.TryGetValue(user, out var moves) ? moves : [];

    private void Forget(string user, IReadOnlyCollection<string> ids)
    {
        if (Moves(user).RemoveAll(m => ids.Contains(m.Id)) > 0)
            Save();
    }

    private bool IsSeen(string user, string place) => _choices.Seen.TryGetValue(user, out var seen) && seen.Any(s => Same(s, place));

    private bool IsFromDrives(string user, string place) => _choices.Places.TryGetValue(user, out var known) && known.Any(k => Same(k.Path, place));

    private void Remember(string user, IEnumerable<ProgramCard> cards)
    {
        var places = cards.Where(c => c.Ready).SelectMany(c => c.Places).Where(p => !IsSeen(user, p)).ToArray();
        if (places.Length == 0 && _choices.Seen.ContainsKey(user))
            return;
        _choices.Seen[user] = [.. (_choices.Seen.GetValueOrDefault(user) ?? []).Concat(places).TakeLast(MostPlaces)];
        Save();
    }

    /// <summary>Под охрану можно без PIN. Если программа открыта, папка закроется, когда из неё выйдут.</summary>
    public GuardActionResult Guard(string user, string id)
    {
        var result = Add(user, id);
        if (result.Success)
        {
            lock (_gate)
            {
                // Человек выбирает, глядя на список: всё, что в нём есть, он видел.
                if (_scans.TryGetValue(user, out var scan))
                    Remember(user, Build(user, scan).Programs);
                Forget(user, [id]);
            }
        }

        return result;
    }

    private GuardActionResult Add(string user, string id)
    {
        if (Get(user, fresh: false).Programs.FirstOrDefault(p => p.Id == id) is not { } card)
            return new(false, GuardProblem.Unknown);
        lock (_gate)
        {
            // Папку берём из своего поиска, а не из просьбы окна.
            if (guard.Programs.Any(p => p.Id == id))
                return GuardActionResult.Ok;
            if (!card.Ready || card.Places is not [var place] || card.ExePath is not { } exe)
                return new(false, GuardProblem.Unknown);
            var result = guard.Add(new(id, place, exe, user));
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
            Moves(user).RemoveAll(m => ids.Contains(m.Id));
            // Копию могли найти по запущенной программе. Закроют её, и вернуть охрану было бы неоткуда.
            var places = _choices.Places.GetValueOrDefault(user) ?? [];
            var copies = cards.Where(c => !c.IsFork && ProgramId.IsCopy(c.Id, c.Places[0]) && !places.Any(p => Same(p.Path, c.Places[0]))).Select(c => new KnownPlace(ProgramId.Base(c.Id, c.Places[0]), c.Places[0]));
            _choices.Places[user] = [.. places.Concat(copies).TakeLast(MostPlaces)];
            Save();
            // Пока папка была закрыта, поиск мог её не видеть: старый список тут уже не годится.
            _scans.Remove(user);
            // Одной просьбой: на неё и дали согласие, а возврат большой папки бывает долгим.
            string[] watched = [.. cards.Select(c => c.Id).Where(id => guard.Programs.Any(p => p.Id == id))];
            if (watched.Length > 0 && guard.RemoveAll(watched) is { Success: false } failed)
                return failed;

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
                    f.ExePath, [.. f.Data.Select(d => d.Path)], f.Unclear, ProgramChoice.Undecided, null)
                {
                    Rivals = f.Rivals,
                    // Portable-версия WinSCP держит вход в ini, про реестр ей говорить неправда.
                    Barrier = entry.Barrier == NoGuard.Registry && f.Data.Any(d => d.Path.EndsWith(".ini", StringComparison.OrdinalIgnoreCase)) ? null : entry.Barrier,
                });
                continue;
            }

            for (var i = 0; i < f.Data.Count; i++)
            {
                var place = f.Data[i].Path;
                var state = guarded.FirstOrDefault(g => Same(g.DataPath, place));
                var stray = f.Data[i].By == FoundBy.DiskSearch;
                var id = state?.Id ?? (i == 0 && !stray && guarded.All(g => g.Id != entry.Id) ? entry.Id : ProgramId.OfCopy(entry.Id, place));
                DateTimeOffset? since = _choices.Skipped.TryGetValue(Key(user, place), out var when) ? when : null;
                var choice = state is not null ? ProgramChoice.Guard : since is not null || links.Any(l => Same(l, place)) ? ProgramChoice.Skip : ProgramChoice.Undecided;
                cards.Add(new(id, entry.Name, entry.Kind, entry.Level, true, i > 0 || stray || !entry.IsFork && ProgramId.IsCopy(id, place), entry.IsFork && state is not null ? state.ExpectedPublisher : entry.Publisher, ExeFor(f, place), [place],
                    i == 0 ? f.Unclear : null, choice, choice == ProgramChoice.Skip ? since : null)
                    { Move = choice == ProgramChoice.Guard ? Moves(user).FirstOrDefault(m => m.Id == id) : null });
            }
        }

        // Программу могли удалить или переставить, а папка всё ещё под охраной: из списка она пропасть не должна.
        foreach (var g in guarded.Where(g => cards.All(c => c.Id != g.Id)))
            cards.Add(new(g.Id, g.Name, g.Kind, ProtectionLevel.Must, true, !ProgramId.IsFork(g.Id) && ProgramId.IsCopy(g.Id, g.DataPath), g.ExpectedPublisher, null, [g.DataPath], null, ProgramChoice.Guard, null) { Move = Moves(user).FirstOrDefault(m => m.Id == g.Id) });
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

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
