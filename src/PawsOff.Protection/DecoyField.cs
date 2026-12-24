using Fsp;
using PawsOff.Core;
using PawsOff.Core.Catalog;

namespace PawsOff.Protection;

internal sealed record GuardedPlace(string Id, string Path);

/// <summary>
/// Приманки. Правила обратны хранилищам: своих данных тут нет, поэтому при любом сомнении приманка уходит и ничего
/// чужого не трогает. Ссылка живёт, только пока жив её том: мёртвая помешала бы поставить настоящую программу.
/// </summary>
/// <param name="data">Папка только для SYSTEM: здесь файлы-пустышки, у которых есть лишь имена, размеры и даты.</param>
/// <param name="report">Номер процесса, программа и файл: содержимое просили прочитать.</param>
internal sealed class DecoyField(DecoyState state, string data, string mounts, Action<int, string, string> report, Func<bool> save, Func<bool> paused, Action<string> log) : IDisposable
{
    private static readonly TimeSpan WatchEvery = TimeSpan.FromMilliseconds(500);

    private sealed class Standing(PlacedDecoy placed, DecoyPlan plan, IReadOnlyList<string> signs)
    {
        public readonly PlacedDecoy Placed = placed;
        public readonly DecoyPlan Plan = plan;
        public readonly IReadOnlyList<string> Signs = signs;
        public FileSystemHost? Host;
        public int Gone;
        public LeftFolder? Folder;
    }

    private readonly Lock _gate = new();
    private readonly List<Standing> _standing = [];
    private Timer? _watch;
    private bool _stopped;
    private volatile DecoyState _state = state;

    public DecoyState State => _state;

    private volatile DecoyLeft? _left;

    public DecoyInfo Info => new(_state.Enabled, [.. _state.Placed.Select(p => new DecoySpot(p.Id, p.ViewPath))], _left);

    /// <summary>Набор изменился.</summary>
    public event Action<DecoyInfo>? Changed;

    /// <summary>Места, где сейчас стоит приманка: свой поиск программ должен их пропускать.</summary>
    public IReadOnlyList<PlacedDecoy> Placed => _state.Placed;

    /// <param name="user">Чей профиль. shortcut: приманки ставим одному человеку, даже если за компьютером работают двое.</param>
    /// <param name="guarded">Папки под охраной.</param>
    public void Start(string? user, IReadOnlyList<GuardedPlace> guarded)
    {
        lock (_gate)
        {
            if (_stopped || _watch is not null)
                return;
            // Стража могли завершить силой, тогда ссылки остались без томов.
            foreach (var old in _state.Placed)
                Unlink(old.Id, old.ViewPath);
            CleanLeft();
            if (!_state.Enabled || user is null || UserProfiles.Folder(user) is not { } folder)
            {
                Change(_state with { Placed = [] });
                return;
            }

            var profile = ProfileEnvironment.For(folder);
            // Ссылка могла пережить и свою запись в настройках. Мёртвая не дала бы поставить настоящую программу.
            foreach (var plan in DecoyPlan.All)
                if (profile.Expand(plan.Place) is { } place)
                    Unlink(plan.Id, place);
            var free = DecoyPlan.All.Where(p => IsFree(p, profile, guarded)).Select(p => p.Id).ToList();
            // Пока нас не было, на место могла встать настоящая программа.
            var kept = _state with { Placed = [.. _state.Placed.Where(p => p.UserSid == user && free.Contains(p.Id))] };
            // Пустышки прежних приманок: даты у новых будут другие.
            var next = kept.Next(free, user, id => profile.Expand(Plan(id)!.Place)!, DateTimeOffset.Now, Random.Shared);
            foreach (var plan in DecoyPlan.All.Where(p => !next.Placed.Any(n => n.Id == p.Id && kept.Placed.Contains(n))))
                Erase(plan.Id);
            Change(next);
            foreach (var placed in _state.Placed)
            {
                var plan = Plan(placed.Id)!;
                Raise(new(placed, plan, [.. plan.Signs.Select(profile.Expand).OfType<string>()]));
            }

            _watch = new Timer(_ => Background.Run(Watch, log), null, WatchEvery, WatchEvery);
        }
    }

    /// <returns>false, если это не записалось.</returns>
    public bool SetEnabled(bool on, string? user, IReadOnlyList<GuardedPlace> guarded)
    {
        lock (_gate)
        {
            if (_state.Enabled == on)
                return true;
            var before = _state;
            _state = _state with { Enabled = on };
            if (!save())
            {
                _state = before;
                return false;
            }

            if (on)
            {
                Start(user, guarded);
                Changed?.Invoke(Info);
                return true;
            }

            _watch?.Dispose();
            _watch = null;
            foreach (var decoy in _standing)
            {
                decoy.Gone = 1;
                Lower(decoy);
                Erase(decoy.Placed.Id);
            }

            _standing.Clear();
            CleanLeft();
            Change(_state with { Placed = [] });
            return true;
        }
    }

    /// <summary>Эту программу берут под охрану: изображать, что она стоит ещё где-то, больше незачем.</summary>
    public void Drop(string id)
    {
        lock (_gate)
            if (_standing.Find(d => IsSame(d.Plan, id)) is { } decoy)
                Leave(decoy, "настоящую программу берут под охрану");
    }

    // Пустую папку оставляли тому, кто писал. Она так и пуста: место снова свободно.
    private void CleanLeft()
    {
        foreach (var left in _state.Left)
        {
            try
            {
                using var parent = SystemFolders.HoldParent(left.Path);
                if (Directory.Exists(left.Path) && Directory.GetCreationTimeUtc(left.Path) == left.Created)
                    Native.RemoveDirectory(left.Path);
            }
            catch (IOException ex)
            {
                log($"пустая папка {left.Path} осталась: {ex.Message}");
            }
        }

        Change(_state with { Left = [] });
    }

    private static bool IsSame(DecoyPlan plan, string id) => id == plan.Id || id.StartsWith(plan.Id + "-", StringComparison.Ordinal);

    private static DecoyPlan? Plan(string id) => DecoyPlan.All.FirstOrDefault(p => p.Id == id);

    private static bool IsFree(DecoyPlan plan, ProfileEnvironment profile, IReadOnlyList<GuardedPlace> guarded) =>
        profile.Expand(plan.Place) is { } place && !Exists(place) && !guarded.Any(g => IsSame(plan, g.Id) || DataLocator.Contains(place, g.Path))
        && !plan.Signs.Select(profile.Expand).OfType<string>().Any(Exists);

    private static bool Exists(string path) => Native.GetFileAttributes(path) != Native.InvalidAttributes;

    // Имя как у хранилищ, иначе вор отличил бы приманку по ссылке. С хранилищем той же программы не спорит: см. IsSame.
    private string Mount(string id) => Path.Combine(mounts, id);
    private string Body(string id) => Path.Combine(data, id);

    private void Raise(Standing decoy)
    {
        var (placed, mount) = (decoy.Placed, Mount(decoy.Placed.Id));
        try
        {
            MakeBody(decoy);
            // Точка прошлого тома после жёсткого выключения ведёт в никуда.
            if (Exists(mount))
                Native.RemoveDirectory(mount);
            decoy.Host = new FileSystemHost(new GuardedVolume(Body(placed.Id), placed.UserSid, (pid, file, access) => Allow(decoy, pid, file, access))) { FileSystemName = "PawsOff" };
            var status = decoy.Host.Mount(mount, null, false, 0);
            if (status < 0)
                throw new IOException($"том не поднялся, 0x{status:X8}");
            _standing.Add(decoy);
            using var parent = SystemFolders.HoldParent(placed.ViewPath);
            SystemFolders.CreateNewLink(placed.ViewPath, mount, placed.Born);
            log($"приманка {placed.Id} стоит: {placed.ViewPath}");
        }
        catch (Exception ex)
        {
            log($"приманка {placed.Id} не встала: {ex.Message}");
            Leave(decoy, why: null);
        }
    }

    private void MakeBody(Standing decoy)
    {
        var body = Body(decoy.Placed.Id);
        SystemFolders.EnsurePrivate(data);
        if (Directory.Exists(body))
            return;
        var born = decoy.Placed.Born.UtcDateTime;
        var age = (int)Math.Max(1, (DateTime.UtcNow - born).TotalMinutes);
        foreach (var (path, min, max) in decoy.Plan.Files)
        {
            var file = Path.Combine(body, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using (var stream = new FileStream(file, FileMode.CreateNew))
            {
                SystemFolders.MakeSparse(stream.SafeFileHandle);
                stream.SetLength(Random.Shared.Next(min, max));
            }

            File.SetCreationTimeUtc(file, born.AddSeconds(Random.Shared.Next(1, 40)));
            File.SetLastWriteTimeUtc(file, born.AddMinutes(Random.Shared.Next(1, age)));
        }

        // Папки после файлов: каждый новый файл обновляет дату своей папки.
        foreach (var folder in Directory.EnumerateDirectories(body, "*", SearchOption.AllDirectories).Append(body))
        {
            Directory.SetCreationTimeUtc(folder, born);
            Directory.SetLastWriteTimeUtc(folder, born.AddMinutes(Random.Shared.Next(1, age)));
        }
    }

    // Мы внутри запроса к тому.
    private bool Allow(Standing decoy, int pid, string file, uint access)
    {
        if (pid == Environment.ProcessId)
            return true;
        // Своей программе хватит имени: вор, который так назовётся, только уберёт приманку, а красть в ней нечего.
        if (DecoyRule.PathOf(pid) is { } exe && decoy.Plan.IsItsOwn(exe))
        {
            LeaveNow(decoy, "пришла сама программа", exe);
            return false;
        }

        switch (DecoyRule.Of(decoy.Plan.IsFolder(file), access))
        {
            case DecoyAnswer.Pass:
                return true;
            case DecoyAnswer.Theft when !paused():
                report(pid, decoy.Placed.Id, decoy.Placed.ViewPath + file);
                return false;
            case DecoyAnswer.Leave:
                LeaveNow(decoy, "на это место пишут", DecoyRule.PathOf(pid));
                return false;
            default:
                return false;
        }
    }

    // Ссылку снимаем до ответа, чтобы повторная попытка попала уже в обычную папку. Том потом: он ждёт, пока мы ответим.
    private void LeaveNow(Standing decoy, string why, string? by)
    {
        if (Interlocked.Exchange(ref decoy.Gone, 1) != 0)
            return;
        if (Unlink(decoy.Placed.Id, decoy.Placed.ViewPath, emptyFolder: true))
            decoy.Folder = new(decoy.Placed.ViewPath, Directory.GetCreationTimeUtc(decoy.Placed.ViewPath));
        _left = new(decoy.Placed.Id, DateTimeOffset.Now, by);
        Background.Start(() =>
        {
            lock (_gate)
                Leave(decoy, $"{why}, {by ?? "кто, не узнал"}");
        }, log);
    }

    private void Leave(Standing decoy, string? why)
    {
        decoy.Gone = 1;
        // Приманки успели выключить: на этом месте может стоять уже другая.
        if (_stopped || _standing.Count > 0 && !_standing.Contains(decoy) && _state.Placed.All(p => p != decoy.Placed))
            return;
        Lower(decoy);
        _standing.Remove(decoy);
        Change(_state with { Placed = [.. _state.Placed.Where(p => p != decoy.Placed)], Left = decoy.Folder is { } folder ? [.. _state.Left, folder] : _state.Left });
        if (why is not null)
            log($"приманка {decoy.Placed.Id} убрана: {why}");
        Erase(decoy.Placed.Id);
    }

    private void Erase(string id) => Background.Run(() =>
    {
        if (Directory.Exists(Body(id)))
            Directory.Delete(Body(id), recursive: true);
    }, log);

    private void Lower(Standing decoy)
    {
        Unlink(decoy.Placed.Id, decoy.Placed.ViewPath);
        decoy.Host?.Unmount();
        decoy.Host?.Dispose();
        decoy.Host = null;
    }

    /// <param name="emptyFolder">Тот, кто сюда пишет, ждёт, что папка есть.</param>
    /// <returns>true, если на месте ссылки теперь пустая папка.</returns>
    private bool Unlink(string id, string place, bool emptyFolder = false)
    {
        try
        {
            using var parent = SystemFolders.HoldParent(place);
            return SystemFolders.RemoveLink(place, Mount(id)) && emptyFolder && Native.CreateDirectory(place, IntPtr.Zero);
        }
        catch (IOException ex)
        {
            log($"ссылка приманки {id} не снята: {ex.Message}");
            return false;
        }
    }

    private void Watch()
    {
        if (!_gate.TryEnter())
            return;
        try
        {
            foreach (var decoy in _standing.Where(d => d.Gone == 0).ToArray())
            {
                if (decoy.Signs.FirstOrDefault(Exists) is { } sign)
                    Leave(decoy, "программу ставят, появилась " + sign);
                else if (!string.Equals(SystemFolders.LinkTarget(decoy.Placed.ViewPath), Mount(decoy.Placed.Id), StringComparison.OrdinalIgnoreCase))
                    Leave(decoy, "ссылку убрали");
                else if (!Exists(Mount(decoy.Placed.Id)))
                    Leave(decoy, "том пропал");
            }
        }
        finally
        {
            _gate.Exit();
        }
    }

    private void Change(DecoyState state)
    {
        if (state == _state)
            return;
        _state = state;
        save();
        Changed?.Invoke(Info);
    }

    /// <summary>Аварийный выход: ничего не оставить.</summary>
    public void Clear()
    {
        Dispose();
        foreach (var plan in DecoyPlan.All)
            Erase(plan.Id);
        _state = new() { Enabled = _state.Enabled };
    }

    // Набор в настройках остаётся: после перезагрузки встанут те же.
    public void Dispose()
    {
        _watch?.Dispose();
        lock (_gate)
        {
            _stopped = true;
            foreach (var decoy in _standing)
                Lower(decoy);
            _standing.Clear();
        }
    }
}
