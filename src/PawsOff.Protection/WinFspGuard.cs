using System.Diagnostics;
using System.Runtime.InteropServices;
using Fsp;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using PawsOff.Core;
using PawsOff.Core.Catalog;

namespace PawsOff.Protection;

/// <summary>
/// Охрана на WinFsp. Том каждого хранилища живёт в папке, куда пишет только SYSTEM, а на месте
/// данных программы стоит ссылка на него. Если служба упадёт, ссылка останется и данные не откроются.
/// Работает только под SYSTEM.
/// </summary>
public sealed class WinFspGuard : IVaultGuard
{
    private static readonly TimeSpan WatchEvery = TimeSpan.FromMilliseconds(500);
    // Повторная попытка поднять том каждые полсекунды забила бы диск и журнал.
    private static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(5);

    private readonly string _mounts;
    private readonly Action<string> _log;
    private readonly Incidents _incidents;
    private readonly GuardConfig _config;
    private readonly string _data;
    private readonly Action<GuardConfig> _save;
    // Список целиком заменяется под _gate: читают его и без блокировки.
    private volatile IReadOnlyList<Vault> _vaults;
    private readonly Lock _gate = new();
    private Timer? _watch;
    private bool _stopped;
    private volatile bool _paused;
    private readonly Lock _pauseGate = new();
    private volatile string? _badge;

    public event Action<DenialAttempt>? Denied;
    public event Action<ProcessKey>? ProcessExited;
    public event Action<ProtectedProgramState>? ProgramChanged;

    /// <summary>Программа обновилась, и её новый код запомнен. Путь её exe.</summary>
    public event Action<string>? CodeUpdated;

    private readonly PluginLock _plugins;

    private sealed class Vault(VaultConfig config, ProgramIdentity identity)
    {
        public volatile VaultConfig Config = config;
        public readonly ProgramIdentity Identity = identity;
        // Пока на объект есть ссылка, сборщик мусора не снимет точку монтирования.
        public FileSystemHost? Host;
        public GuardedVolume? Volume;
        public CodeVault? Code;
        public long CodeRetryAt;
        public string? CodeProblem;
        public SafeFileHandle? Link;
        public ProtectionStatus Status = ProtectionStatus.Off;
        public string? Problem;
        public long RetryAt;
        public volatile IReadOnlyList<KnownModule> NewPlugins = [];
        public bool HasLogin, Leftovers;
        public IReadOnlyList<string> Survivors = [];
        public long SurvivorsAt;
        public string? OpenAs;
        public bool Stale, LosesLogins, Loose;
        public long NetworkAt;
    }

    /// <param name="data">Папка службы, закрытая от всех, кроме SYSTEM.</param>
    /// <param name="mounts">Папка для томов: пользователю только чтение.</param>
    /// <param name="save">Записать настройки охраны; без него программы нельзя ни добавить, ни убрать.</param>
    public WinFspGuard(GuardConfig config, string data, string mounts, Action<string>? log = null, Action<GuardConfig>? save = null)
    {
        _config = config;
        _data = data;
        _save = save ?? (_ => throw new IOException("настройки охраны открыты только для чтения"));
        Settings = config.Settings with { ObservationMode = false }; // shortcut: наблюдение без запрета ещё не сделано
        _mounts = mounts;
        _log = log ?? (_ => { });
        _plugins = new(_log);
        var quarantine = Path.Combine(data, "quarantine");
        Directory.CreateDirectory(quarantine);
        _quarantine = new(quarantine, _log);
        _quarantine.Sweep();
        _incidents = new Incidents(Settings, new FirstSeen(Path.Combine(data, "seen.txt")), _quarantine,
            OwnExes.In(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."))), Path.Combine(data, "frozen.json"), _log)
        {
            IsQuiet = (id, path, publisher) => _vaults?.FirstOrDefault(v => v.Config.Id == id)?.Config.IsQuiet(path, publisher) == true,
        };
        _incidents.Denied += a => Denied?.Invoke(a);
        _incidents.Exited += k => ProcessExited?.Invoke(k);
        var catalog = ProgramCatalog.LoadAll();
        _vaults = [.. config.Vaults.Select(v => Create(v.WithRules(catalog).WithoutOldPlace()))];
        _decoys = new(config.Decoys, Path.Combine(_data, "decoys"), _mounts, Caught, () => Save() is null, () => _paused, _log);
        _decoys.Changed += d => DecoysChanged?.Invoke(d);
        _movedExe = _vaults.Where((v, i) => v.Config.Exe != config.Vaults[i].Exe).Select(v => $"{v.Config.Id}: программу переставили, теперь {v.Config.Exe}").ToArray();
    }

    private readonly QuarantineStore _quarantine;
    public IQuarantine Quarantine => _quarantine;

    private readonly string[] _movedExe;
    private readonly DecoyField _decoys;
    private readonly Lock _saveGate = new();

    public event Action<DecoyInfo>? DecoysChanged;
    public DecoyInfo Decoys => _decoys.Info;

    public GuardActionResult SetDecoys(bool on)
    {
        if (!_decoys.SetEnabled(on, DecoyUser, GuardedPlaces))
            return new(false, GuardProblem.NotSaved);
        _log(on ? "приманки включены" : "приманки выключены");
        return GuardActionResult.Ok;
    }

    // Имя интерпретатора ничего не говорит, важно, что ему велели сделать.
    private static string? ScriptOf(int pid)
    {
        const int longest = 400;
        using var process = Processes.Open(pid, Native.ProcessQueryLimited);
        if (process.IsInvalid || Processes.ImagePath(process) is not { } path || !TheftSignsReader.IsRunner(path))
            return null;
        var line = WindowsSources.CommandLine(process)?.Trim();
        return line is { Length: > longest } ? line[..longest] + "…" : line is "" ? null : line;
    }

    private string? DecoyUser => _vaults.FirstOrDefault(IsWanted)?.Config.UserSid;
    private GuardedPlace[] GuardedPlaces => [.. _vaults.Select(v => new GuardedPlace(v.Config.Id, v.Config.ViewPath))];

    private void Caught(int pid, string program, string file)
    {
        foreach (var culprit in DecoyRule.Culprits(pid))
        {
            _incidents.Report(culprit, new Rejection(DenialReason.Decoy, ScriptOf(culprit)), program, file);
            if (_incidents.Frozen.Any(f => f.Pid == culprit))
                return;
        }
    }

    private Vault Create(VaultConfig v)
    {
        Vault? made = null;
        var code = v.Scripts.Count == 0 ? null : new ProgramCode(v.Scripts, ChangeJournal.Touched, v.ScriptParts);
        var identity = new ProgramIdentity(v.Exe, v.Publisher, Path.Combine(_data, $"known-{v.Id}.txt"), v.Masks, v.Require)
        {
            User = v.UserSid, Product = v.Product, OnlyFrom = v.Kind == ProgramKind.Browser ? v.Publisher ?? "" : null,
            Forbid = v.Forbid, ForbidEnv = v.ForbidEnv, Inner = v.Inner, Plugins = new(v.Plugins, v.Modules), HoldPlugins = v.Plugins.Count == 0 ? null : () => _plugins.Hold(v.Id, v.Plugins),
            CheckCode = code is null ? null : (exe, start) =>
            {
                var version = WindowsSources.FileVersion(exe);
                if (v.ScriptsUntil is { } until && version >= until)
                    return null;
                var verdict = code.Check(exe, start, made!.Config.Modules, version);
                if (verdict.Fresh.Count > 0)
                    Background.Start(() => Learn(made, exe, verdict.Fresh), _log);
                return verdict.Bad;
            },
        };
        var vault = made = new Vault(v, identity) { Loose = v.IsLoose() };
        // Мы внутри запроса файла: ждать здесь блокировку или окно нельзя.
        identity.PluginsChecked += found => Background.Start(() => Tell(vault, found), _log);
        return vault;
    }

    // Запомнить сразу: пока новая версия не записана, её подмену мы приняли бы за неё саму.
    private void Learn(Vault vault, string exe, IReadOnlyList<KnownModule> found)
    {
        lock (_gate)
        {
            var before = vault.Config;
            // Процессов у программы несколько, и каждый увидел новую версию.
            var fresh = found.Where(f => !before.Modules.Any(m => m.IsCode && (!f.IsPart && m.Hash == f.Hash || m.Path.Equals(f.Path, StringComparison.OrdinalIgnoreCase)))).ToArray();
            if (_stopped || !_vaults.Contains(vault) || fresh.Length == 0)
                return;
            // shortcut: части прежних версий не забываем, иначе вор взял бы старую папку; чистить, если настройки разрастутся.
            vault.Config = before with { Modules = [.. before.Modules, .. fresh] };
            if (Save() is not null)
            {
                vault.Config = before;
                return;
            }

            foreach (var code in fresh)
                _log($"{before.Id}: запомнил код {code.Path}");
            // Первый раз это не обновление: сверять было не с чем.
            if (!before.Modules.Any(m => m.IsCode))
                return;
        }

        CodeUpdated?.Invoke(exe);
    }

    private void Tell(Vault vault, IReadOnlyList<KnownModule> found)
    {
        if (found.Count == 0 && vault.NewPlugins.Count == 0)
            return;
        vault.NewPlugins = found;
        foreach (var plugin in found)
            _log($"{vault.Config.Id}: {(plugin.IsCode ? "код программы не тот, что запомнен:" : "незнакомый плагин без подписи")} {plugin.Path}");
        Set(vault, vault.Status, vault.Problem, always: true);
    }

    public GuardActionResult Trust(string id, IReadOnlyCollection<string> hashes)
    {
        lock (_gate)
        {
            if (_vaults.FirstOrDefault(v => v.Config.Id == id && IsWanted(v)) is not { } vault)
                return new(false, GuardProblem.Unknown);
            // Только то, что человек видел: рядом мог успеть появиться ещё один плагин.
            var known = vault.NewPlugins.Where(p => p.Hash.Length > 0 && hashes.Contains(p.Hash)).ToArray();
            if (known.Length == 0)
                return new(false, GuardProblem.Unknown);
            var before = vault.Config;
            // Прошлую версию того же файла забываем: в ней могли найти дыру. Код программы помним: правку могут и убрать.
            vault.Config = before with { Modules = [.. before.Modules.Where(m => m.IsCode || !known.Any(k => k.Path.Equals(m.Path, StringComparison.OrdinalIgnoreCase))), .. known] };
            if (Save() is { } failed)
            {
                vault.Config = before;
                return failed;
            }

            vault.Identity.Plugins = new(vault.Config.Plugins, vault.Config.Modules);
            vault.NewPlugins = [.. vault.NewPlugins.Except(known)];
            Set(vault, vault.Status, vault.Problem, always: true);
            return GuardActionResult.Ok;
        }
    }

    /// <summary>Настройки, как они есть сейчас, вместе с добавленным на ходу.</summary>
    public GuardConfig Config => _config with { Vaults = [.. _vaults.Select(v => v.Config)], Decoys = _decoys.State };

    public VaultMap Vaults => new([.. _vaults.Select(v => new VaultPlace(
        v.Config.Id, v.Config.ViewPath, v.Config.RealPath, v.Config.Exe, v.Config.UserSid, v.Config.Stage != VaultStage.Taking, IsWanted(v))),
        .. _decoys.Placed.Select(d => new VaultPlace(d.Id, d.ViewPath, "", "", d.UserSid, Linked: false, Wanted: false, Decoy: true))]);

    public GuardSettings Settings { get; }

    public IReadOnlyList<ProtectedProgramState> Programs => [.. _vaults.Where(IsWanted).Select(State)];

    private static bool IsWanted(Vault v) => v.Config.Stage != VaultStage.Releasing;

    private ProtectedProgramState State(Vault v) =>
        new(v.Config.Id, v.Config.Name, v.Config.Kind, _paused ? ProtectionStatus.Off : v.Status, v.Config.ViewPath, v.Config.Publisher, v.Problem) { NewPlugins = v.NewPlugins, Plugins = [.. v.Config.Modules.Where(m => !m.IsCode).Select(m => m.Path)], HasLogin = v.HasLogin, Leftovers = v.Leftovers, Stale = v.Stale, OpenAs = v.Stale || v.Problem == GuardProblem.Running ? v.OpenAs : null, LosesLogins = v.LosesLogins, Loose = v.Loose };

    public void Start()
    {
        Process.EnterDebugMode(); // иначе процесс с урезанными правами доступа не проверить и не заморозить
        SystemFolders.EnsureReadable(_mounts);
        Background.Run(_incidents.Adopt, _log);
        lock (_gate)
        {
            foreach (var line in _movedExe)
                _log(line);
            // Не записалось, так запишется со следующей правкой: работаем уже с новым местом.
            if (_movedExe.Length > 0)
                Save();
            foreach (var vault in _vaults)
            {
                try
                {
                    _plugins.Adopt(vault.Config.Id, vault.Config.Plugins);
                    Advance(vault);
                }
                catch (Exception ex)
                {
                    // Остальные папки и повторные попытки от неё не зависят.
                    _log($"{vault.Config.Id}: охрана не включилась: {ex}");
                    Set(vault, ProtectionStatus.Error, ex.Message);
                }
            }

            if (!_stopped)
                _watch = new Timer(_ => Background.Run(Watch, _log), null, WatchEvery, WatchEvery);
        }

        _ = Task.Run(ShowBadge);
        // После хранилищ: данные важнее.
        Background.Start(() => _decoys.Start(DecoyUser, GuardedPlaces), _log);
    }

    // Только после того, как папки закрыты: рисование занимает время, а охрана без значка обойдётся.
    private void ShowBadge()
    {
        try
        {
            var badge = FolderBadge.Create(_mounts);
            lock (_gate)
            {
                if (_stopped)
                    return;
                _badge = badge;
                foreach (var vault in _vaults.Where(v => v.Status == ProtectionStatus.Protected && IsWanted(v)))
                {
                    SystemFolders.MarkLink(vault.Config.ViewPath, custom: true);
                    ProgramChanged?.Invoke(State(vault));
                }
            }
        }
        catch (Exception ex)
        {
            _log("значок папки не нарисован: " + ex.Message);
        }
    }

    // Тома остаются на месте и пускают всех: если их снять, программы не найдут своих данных.
    // shortcut: файл, открытый посторонним на паузе, остаётся у него открытым и после неё.
    public bool SetPaused(bool paused)
    {
        // Не под _gate: его держит перенос большой папки, а вернуть охрану надо сразу.
        lock (_pauseGate)
        {
            if (_paused == paused)
                return true;
            _paused = paused;
            _log(paused ? "охрана выключена до перезагрузки или запуска программы" : "охрана снова включена");
        }

        foreach (var vault in _vaults.Where(IsWanted))
            ProgramChanged?.Invoke(State(vault));
        return true;
    }

    /// <summary>Снять охрану совсем и вернуть папки программ на место. Только после ключа восстановления.</summary>
    /// <returns>Имена хранилищ, которые вернуть не удалось, с причиной.</returns>
    public IReadOnlyDictionary<string, RecoveryProblem> Dismantle()
    {
        var problems = new Dictionary<string, RecoveryProblem>();
        _decoys.Clear();
        lock (_gate)
        {
            _stopped = true;
            foreach (var vault in _vaults)
            {
                _plugins.Release(vault.Config.Id);
                if (GiveCodeBack(vault) is { } stuck)
                    problems[vault.Config.Id] = stuck;
                Lower(vault);
                if (VaultRestore.Run(vault.Config.RealPath, vault.Config.ViewPath, Mount(vault), vault.Config.Stage != VaultStage.Taking) is { } problem)
                    problems[vault.Config.Id] = problem;
                Set(vault, ProtectionStatus.Off, null);
                _log($"{vault.Config.Id}: {problems.GetValueOrDefault(vault.Config.Id)?.ToString() ?? "охрана снята, папка на месте"}");
            }
        }

        return problems;
    }

    public GuardActionResult Add(GuardRequest request)
    {
        var catalog = ProgramCatalog.LoadAll();
        var folder = UserProfiles.Folder(request.User);
        var others = _vaults.Where(v => v.Config.Id != request.Id).Select(v => v.Config.ViewPath);
        if (GuardClaim.Check(request, catalog, folder, [.. Own(request.DataPath), .. others],
                exe => Limited.Run("fork " + exe, ProgramIdentity.FileLimit, () => BrowserFork.Look(exe, ProfileEnvironment.For(folder!), new PhysicalFileSystem(), WindowsSources.ReadText), out var fork) ? fork : null,
                WindowsSources.NameInside) is not { } rules
            // В закрытую папку сами не заглядываем: спросили бы собственный том.
            || _vaults.All(v => v.Config.Id != request.Id) && !GuardClaim.HasMarks(ProgramId.Find(catalog, request.Id, request.DataPath)!, request.DataPath))
        {
            _log($"{request.Id}: просят сторожить {request.DataPath} для {request.Exe}, это не похоже на данные программы, отказано");
            return new(false, GuardProblem.Unknown);
        }

        // Подпись смотрим до блокировки: это чтение всего файла программы.
        if (ProgramId.IsFork(request.Id))
        {
            var look = Signatures.Look(request.Exe, ProgramIdentity.FileLimit);
            if (!look.InTime || GuardClaim.Sign(rules, look.Publisher, look.Unsigned, WindowsSources.IsProtected(request.Exe), WindowsSources.ProductOf(request.Exe), folder!) is not { } signed)
                return new(false, GuardProblem.BadSignature);
            rules = signed;
        }
        else if (!string.Equals(Signatures.Publisher(request.Exe), rules.Publisher, StringComparison.Ordinal))
        {
            return new(false, GuardProblem.BadSignature);
        }

        // Эти плагины уже работали с открытыми данными: отказ им ничего бы не спас, а программу сломал бы.
        rules = rules with { Modules = PawsOff.Protection.Plugins.Unsigned(rules.Plugins) };
        // С кодом так же. Не прочитался сейчас, запомним при первом запуске.
        if (rules.Scripts.Count > 0)
            rules = rules with { Modules = [.. rules.Modules, .. new ProgramCode(rules.Scripts, ChangeJournal.Touched, rules.ScriptParts).All(request.Exe)] };
        lock (_gate)
        {
            if (_stopped)
                return new(false, GuardProblem.NotSaved);
            var before = _vaults;
            if (before.FirstOrDefault(v => v.Config.Id == request.Id) is { } known)
            {
                // Папка ещё не вернулась на место, хватит передумать обратно.
                if (IsWanted(known))
                    return GuardActionResult.Ok;
                if (Change(known, VaultStage.Guarded) is { } failed)
                    return failed;
                Set(known, known.Status, null, always: true);
                return GuardActionResult.Ok;
            }

            if (VaultTake.Place(request.DataPath, request.Id, _data) is not { } real)
                return new(false, GuardProblem.BadDisk);
            var vault = Create(rules with { RealPath = real });
            _vaults = [.. before, vault];
            if (Save() is { } notSaved)
            {
                _vaults = before;
                return notSaved;
            }

            _log($"{request.Id}: беру под охрану {request.DataPath}");
            _decoys.Drop(request.Id);
            Advance(vault);
            // Первая программа: до неё ставить приманки было некому.
            Background.Start(() => _decoys.Start(DecoyUser, GuardedPlaces), _log);
            return GuardActionResult.Ok;
        }
    }

    private IEnumerable<string> Own(string place) =>
    [
        _data, _mounts, Environment.GetFolderPath(Environment.SpecialFolder.Windows), Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..")).TrimEnd('\\'),
        Path.Combine(Path.GetPathRoot(place) ?? "", VaultTake.OtherDrives),
    ];

    public GuardActionResult Remove(string id)
    {
        lock (_gate)
        {
            if (_vaults.FirstOrDefault(v => v.Config.Id == id && IsWanted(v)) is not { } vault)
                return GuardActionResult.Ok;
            if (vault.Config.Stage == VaultStage.Taking)
            {
                // Папка ещё на своём месте, возвращать нечего. Если уже переехала, идём общим путём.
                if (!Directory.Exists(vault.Config.RealPath))
                    return Forget(vault) ?? GuardActionResult.Ok;
            }

            if (Change(vault, VaultStage.Releasing) is { } failed)
                return failed;
            _log($"{id}: больше не сторожу");
            Advance(vault);
            return GuardActionResult.Ok;
        }
    }

    private GuardActionResult? Change(Vault vault, VaultStage stage)
    {
        var before = vault.Config;
        vault.Config = before with { Stage = stage };
        if (Save() is not { } failed)
            return null;
        vault.Config = before;
        return failed;
    }

    private GuardActionResult? Forget(Vault vault)
    {
        var before = _vaults;
        _vaults = [.. before.Where(v => v != vault)];
        if (Save() is not { } failed)
        {
            _plugins.Release(vault.Config.Id);
            return null;
        }

        _vaults = before;
        return failed;
    }

    private GuardActionResult? Save()
    {
        try
        {
            lock (_saveGate)
                _save(Config);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log("настройки охраны не записались: " + ex.Message);
            return new(false, GuardProblem.NotSaved);
        }
    }

    /// <summary>Сделать для папки то, чего требует её шаг. Повторять можно сколько угодно раз.</summary>
    private void Advance(Vault vault)
    {
        vault.RetryAt = Environment.TickCount64 + (long)RetryEvery.TotalMilliseconds;
        switch (vault.Config.Stage)
        {
            case VaultStage.Taking when Take(vault):
            case VaultStage.Guarded:
                Raise(vault);
                break;
            case VaultStage.Releasing:
                Release(vault);
                break;
        }
    }

    private bool Take(Vault vault)
    {
        var config = vault.Config;
        string? problem = null;
        try
        {
            // Есть в хранилище, значит, перенести успели, а записать это нет.
            if (Directory.Exists(config.RealPath))
                VaultTake.Seal(config.RealPath);
            else if (!Directory.Exists(config.ViewPath))
                problem = GuardProblem.NoData;
            // Программа держит файлы открытыми: перенос всё равно бы не прошёл, а она осталась бы без данных.
            else if (Processes.Running(config.Exe, config.Masks).ToArray() is { Length: > 0 } open)
                (problem, vault.OpenAs) = (GuardProblem.Running, OpenAs(vault, open));
            else
                VaultTake.Run(config.ViewPath, config.RealPath);
            if (problem is null && Change(vault, VaultStage.Guarded) is not null)
                problem = GuardProblem.NotSaved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (vault.Problem != GuardProblem.Busy)
                _log($"{config.Id}: папка не перенеслась: {ex.Message} {ex.InnerException?.Message}");
            problem = GuardProblem.Busy;
        }

        if (problem is null)
            return true;
        // Если папка уже в хранилище, она закрыта от всех, и это ошибка, а не «открыто».
        Set(vault, Directory.Exists(config.RealPath) ? ProtectionStatus.Error : ProtectionStatus.Off, problem);
        return false;
    }

    // Пока программа открыта, её файлы лежат на томе: снять его значит выдернуть их у неё из рук.
    private void Release(Vault vault)
    {
        if (Processes.IsRunning(vault.Config.Exe, vault.Config.Masks))
        {
            if (vault.Host is null)
                Raise(vault);
            return;
        }

        if (GiveCodeBack(vault) is { } stuck)
        {
            if (vault.Problem != stuck.ToString())
                _log($"{vault.Config.Id}: код программы не вернулся: {stuck}");
            vault.Problem = stuck.ToString();
            return;
        }

        Lower(vault);
        if (VaultRestore.Run(vault.Config.RealPath, vault.Config.ViewPath, Mount(vault), wasTaken: true)?.ToString() is { } problem)
        {
            if (vault.Problem != problem)
                _log($"{vault.Config.Id}: {problem}");
            vault.Problem = problem;
            // Не вернулась, пусть хотя бы открывается через том.
            if (Directory.Exists(vault.Config.RealPath))
                Raise(vault);
            return;
        }

        if (Forget(vault) is null)
            _log($"{vault.Config.Id}: папка вернулась на место");
    }

    private string Mount(Vault vault) => Path.Combine(_mounts, vault.Config.Id);

    /// <summary>Закрыть от правок скрипты программы. Данные к этому времени уже закрыты и от этого шага не зависят.</summary>
    private void KeepCode(Vault vault)
    {
        var config = vault.Config;
        if (vault.Code?.IsAlive == true || Environment.TickCount64 < vault.CodeRetryAt || config.CodeAt is null && config.Code is null)
            return;
        vault.CodeRetryAt = Environment.TickCount64 + (long)RetryEvery.TotalMilliseconds;
        try
        {
            vault.Code?.Lower();
            vault.Code = null;
            if (config.CodeAt is null)
            {
                // Забираем только у закрытой программы: открытая держит эти файлы.
                var home = Path.GetDirectoryName(config.Exe)!;
                if (!Directory.Exists(Path.Combine(home, config.Code!.Folder)) || Processes.IsRunning(config.Exe, config.Masks)
                    || VaultTake.Place(home, CodeId(vault), _data) is not { } real)
                    return;
                // Сначала запись, потом перенос: убьют посередине, и мы будем знать, где искать.
                vault.Config = config with { CodeAt = new(home, real) };
                if (Save() is not null)
                {
                    vault.Config = config;
                    return;
                }
            }

            var code = Code(vault)!;
            if (!code.CanTake)
                throw new DirectoryNotFoundException("нет папки со скриптами");
            vault.Code = code;
            code.Raise();
            vault.CodeProblem = null;
            _log($"{config.Id}: код программы закрыт от правок");
        }
        catch (Exception ex)
        {
            vault.Code?.Lower();
            vault.Code = null;
            if (vault.CodeProblem != ex.Message)
                _log($"{config.Id}: код программы не закрылся: {ex}");
            vault.CodeProblem = ex.Message;
        }
    }

    private static string CodeId(Vault vault) => vault.Config.Id + "-code";

    private CodeVault? Code(Vault vault)
    {
        if (vault.Config is not { CodeAt: { } at, Code: { } code } config)
            return null;
        // Обновить Steam может любой пользователь компьютера, поэтому владельца процесса здесь не сверяем.
        var writer = new ProgramIdentity(config.Exe, config.Publisher, Path.Combine(_data, $"known-{CodeId(vault)}.txt"))
        {
            Forbid = config.Forbid, ForbidEnv = config.ForbidEnv,
        };
        // Когда она запущена, неважно: пустыми файлами, как данные, скрипты она не затрёт.
        writer.GuardedFrom(DateTimeOffset.FromFileTime(0));
        CodeVault? made = null;
        return made = new CodeVault(at.Home, code.Folder, code.Staging, at.Real, Path.Combine(_mounts, CodeId(vault)), (pid, file, access) =>
        {
            if (!CodeVault.IsChange(access) || _paused || pid == Environment.ProcessId || writer.Check(pid) is not { } rejection)
                return true;
            _incidents.Report(pid, rejection.Reason == DenialReason.OtherProgram ? new(DenialReason.ChangedCode) : rejection, config.Id, made!.Shown(file));
            return false;
        });
    }

    private RecoveryProblem? GiveCodeBack(Vault vault)
    {
        if ((vault.Code ?? Code(vault)) is not { } code)
            return null;
        if (code.Restore() is { } problem)
        {
            // Не вернулся, пусть работает через том: без своих скриптов программа не покажет и окна.
            if (!_stopped)
                KeepCode(vault);
            return problem;
        }

        vault.Code = null;
        vault.Config = vault.Config with { CodeAt = null };
        Save();
        return null;
    }

    // Сбой одного хранилища не должен оставить без охраны остальные.
    private void Raise(Vault vault)
    {
        try
        {
            Protect(vault);
            Set(vault, ProtectionStatus.Protected, null);
            _log($"{vault.Config.Id}: охрана включена");
            if (vault.Config.Stage == VaultStage.Guarded)
                KeepCode(vault);
        }
        catch (Exception ex)
        {
            Lower(vault);
            vault.RetryAt = Environment.TickCount64 + (long)RetryEvery.TotalMilliseconds;
            var problem = ex switch
            {
                DirectoryNotFoundException when !Directory.Exists(vault.Config.RealPath) => GuardProblem.NoData,
                DllNotFoundException => GuardProblem.NoDriver,
                _ => ex.Message,
            };
            // Попытки идут каждые пять секунд, одну и ту же причину пишем один раз.
            if (vault.Status != ProtectionStatus.Error || vault.Problem != problem)
                _log($"{vault.Config.Id}: охрана не включилась: {ex}");
            Set(vault, ProtectionStatus.Error, problem);
        }
    }

    private void Protect(Vault vault)
    {
        var (config, mount) = (vault.Config, Mount(vault));
        if (!Directory.Exists(config.RealPath))
            throw new DirectoryNotFoundException($"Нет папки с данными: {config.RealPath}");
        SystemFolders.EnsurePrivate(config.RealPath);
        EnsureDriver();

        using var parent = SystemFolders.HoldParent(config.ViewPath);
        // Пока службы не было, на этом месте могли создать папку или чужую ссылку. Не удаляем, отодвигаем.
        if (Native.GetFileAttributes(config.ViewPath) != Native.InvalidAttributes && !Linked(vault))
        {
            var aside = $"{config.ViewPath}.foreign-{DateTime.Now:yyyyMMdd-HHmmss}";
            Directory.Move(config.ViewPath, aside);
            _log($"{config.Id}: на месте данных было чужое, отложено: {aside}");
        }

        // После жёсткого выключения точка прошлого тома ведёт в никуда, WinFsp на ней падает с 0xC000003A.
        // RemoveDirectory убирает только саму точку или пустую папку.
        if (Native.GetFileAttributes(mount) != Native.InvalidAttributes)
            Native.RemoveDirectory(mount);

        var volume = new GuardedVolume(config.RealPath, config.UserSid, (pid, file, access) => Allow(vault, pid, file, access),
            () => _paused || !IsWanted(vault) ? null : _badge, config.Secrets.Count == 0 ? null : config.IsSecret);
        vault.Volume = volume;
        vault.Host = new FileSystemHost(volume) { FileSystemName = "PawsOff" };
        var status = vault.Host.Mount(mount, null, false, 0);
        if (status < 0)
            throw new IOException($"Том не поднялся, 0x{status:X8}");
        ModuleCheck.Volumes[config.Id] = new(SystemFolders.DevicePath(mount), config.RealPath, config.ViewPath);
        vault.Link = SystemFolders.PlaceOwnLink(config.ViewPath, mount, config.UserSid);
        SystemFolders.MarkLink(config.ViewPath, custom: _badge is not null);
        vault.Identity.GuardedFrom(DateTimeOffset.Now);
        (vault.Survivors, vault.SurvivorsAt) = (vault.Identity.Survivors(), Environment.TickCount64);
    }

    // Если WinFsp не загрузится внутри своей обёртки, .NET запомнит неудачу до конца процесса, и следующие
    // попытки будут бесполезны. Поэтому сначала пробуем сами, тем же путём, что и обёртка.
    internal static void EnsureDriver()
    {
        var folder = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\WinFsp", "InstallDir", null) as string
            ?? throw new DllNotFoundException("WinFsp не установлен");
        if (!NativeLibrary.TryLoad(Path.Combine(folder, "bin", "winfsp-x64.dll"), out _))
            throw new DllNotFoundException($"WinFsp не загрузился: {folder}");
    }

    private bool Linked(Vault vault) =>
        string.Equals(SystemFolders.LinkTarget(vault.Config.ViewPath), Mount(vault), StringComparison.OrdinalIgnoreCase);

    private bool Allow(Vault vault, int pid, string file, uint access)
    {
        // Себя пускаем: страж и так читает хранилище напрямую, а отказать себе значило бы отказать программе.
        if (_paused || !IsWanted(vault) || pid == Environment.ProcessId
            || (vault.Identity.Check(pid) ?? (vault.Config.IsCopying(file, access) ? new Rejection(DenialReason.OwnCopy, Path.GetFileName(file)) : null)) is not { } rejection)
            return true;
        if (vault.Config.IsTaskbarIcon(file, access) && Processes.IsExplorer(pid))
            return true;
        _incidents.Report(pid, rejection, vault.Config.Id, vault.Config.ViewPath + file);
        return false;
    }

    private void Watch()
    {
        // Предыдущий проход ещё не закончился.
        if (!_gate.TryEnter())
            return;
        try
        {
            if (_stopped)
                return;
            foreach (var vault in _vaults)
            {
                _plugins.Release(vault.Config.Id, () => !Processes.IsRunning(vault.Config.Exe, vault.Config.Masks));
                if (vault.Config.Stage != VaultStage.Guarded)
                {
                    if (Environment.TickCount64 >= vault.RetryAt)
                        Advance(vault);
                }
                else if (vault.Status == ProtectionStatus.Protected)
                {
                    var alive = Native.GetFileAttributes(Mount(vault)) is not Native.InvalidAttributes and var a
                                && (a & (uint)FileAttributes.ReparsePoint) != 0 && Linked(vault);
                    if (alive)
                    {
                        KeepCode(vault);
                        CheckLogin(vault);
                        CheckLeftovers(vault);
                        CheckSurvivors(vault);
                        CheckNetwork(vault);
                        continue;
                    }

                    _log($"{vault.Config.Id}: том пропал, поднимаю заново");
                    Lower(vault);
                    Raise(vault);
                }
                else if (Environment.TickCount64 >= vault.RetryAt)
                {
                    Raise(vault);
                }
            }
        }
        finally
        {
            _gate.Exit();
        }
    }

    public GuardActionResult Clear(string id)
    {
        lock (_gate)
        {
            if (_paused || _vaults.FirstOrDefault(v => v.Config.Id == id && IsWanted(v)) is not { Status: ProtectionStatus.Protected, Config.Successor: { } next } vault
                || !_vaults.Any(v => v.Config.Id == next && v.Config.UserSid == vault.Config.UserSid && IsWanted(v) && v.Status == ProtectionStatus.Protected
                    && v.Config.LoginFile is { } login && File.Exists(Path.Combine(v.Config.RealPath, login))))
                return new(false, GuardProblem.Unknown);
            if (Processes.IsRunning(vault.Config.Exe, vault.Config.Masks))
                return new(false, GuardProblem.Running);
            try
            {
                foreach (var item in new DirectoryInfo(vault.Config.RealPath).EnumerateFileSystemInfos())
                {
                    if (item is DirectoryInfo folder)
                        folder.Delete(recursive: true);
                    else
                        item.Delete();
                }

                _log($"{id}: старые данные стёрты");
                return GuardActionResult.Ok;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log($"{id}: старые данные стёрты не все: {ex.Message}");
                return new(false, GuardProblem.Busy);
            }
            finally
            {
                CheckLeftovers(vault);
            }
        }
    }

    private void CheckLeftovers(Vault vault)
    {
        if (vault.Config.Successor is null || HasAny(vault.Config.RealPath) is var has && has == vault.Leftovers)
            return;
        vault.Leftovers = has;
        Set(vault, vault.Status, vault.Problem, always: true);
    }

    private static bool HasAny(string folder)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(folder).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void CheckLogin(Vault vault)
    {
        if (vault.Config.LoginFile is not { } file || File.Exists(Path.Combine(vault.Config.RealPath, file)) is var has && has == vault.HasLogin)
            return;
        vault.HasLogin = has;
        Set(vault, vault.Status, vault.Problem, always: true);
    }

    // https://github.com/winfsp/winfsp/issues/705: до тома песочница не доходит, и отказа мы бы даже не увидели.
    private void CheckNetwork(Vault vault)
    {
        if (vault.Config.Kind != ProgramKind.Browser || Environment.TickCount64 - vault.NetworkAt < 10_000)
            return;
        vault.NetworkAt = Environment.TickCount64;
        if (vault.Config.IsLoose() is var loose && loose != vault.Loose)
        {
            vault.Loose = loose;
            Set(vault, vault.Status, vault.Problem, always: true);
        }

        var found = Processes.CommandLines(vault.Config.Exe, vault.Config.Masks).Any(LaunchRule.HasNetworkSandbox);
        if (found == vault.LosesLogins)
            return;
        vault.LosesLogins = found;
        if (found)
            _log($"{vault.Config.Id}: сетевой процесс в песочнице, до тома ему не дойти");
        Set(vault, vault.Status, vault.Problem, always: true);
    }

    private static string? OpenAs(Vault vault, IEnumerable<string> paths) => UserProfiles.Folder(vault.Config.UserSid) is { } profile
        ? ProgramCatalog.OpenAs(vault.Config.Id, paths, ProfileEnvironment.For(profile), ProgramCatalog.Load()) : null;

    // Одни программы без своих файлов сразу вылетают, другие живут дальше и молча ничего не сохраняют. Первым даём время выйти.
    private void CheckSurvivors(Vault vault)
    {
        if (vault.Survivors.Count == 0 && !vault.Stale || Environment.TickCount64 - vault.SurvivorsAt < 5000)
            return;
        vault.Survivors = [.. vault.Survivors.Where(ProgramIdentity.IsAlive)];
        if (vault.Survivors.Count > 0 == vault.Stale)
            return;
        vault.Stale = !vault.Stale;
        vault.OpenAs = OpenAs(vault, vault.Survivors.Select(ProgramIdentity.PathOf).OfType<string>());
        _log($"{vault.Config.Id}: " + (vault.Stale ? "открыта с прошлого тома, новое может не сохраниться" : "прошлые процессы вышли"));
        Set(vault, vault.Status, vault.Problem, always: true);
    }

    private void Set(Vault vault, ProtectionStatus status, string? problem, bool always = false)
    {
        if (!always && vault.Status == status && vault.Problem == problem)
            return;
        (vault.Status, vault.Problem) = (status, problem);
        // О папке, которую уже не сторожим, окну знать незачем: из списка она ушла.
        if (IsWanted(vault))
            ProgramChanged?.Invoke(State(vault));
    }

    private static void Lower(Vault vault)
    {
        ModuleCheck.Volumes.TryRemove(vault.Config.Id, out _);
        vault.Link?.Dispose();
        vault.Link = null;
        vault.Host?.Unmount();
        vault.Host?.Dispose();
        vault.Host = null;
        vault.Volume?.CloseLeft();
        vault.Volume = null;
    }

    // Старый Discord и Phoenix бывают в двух папках сразу, а программа одна.
    public IReadOnlyList<OpenProgram> Open => [.. _vaults.Where(IsWanted).Select(v => v.Config)
        .Select(c => new OpenProgram(c.Id, c.Name, c.Kind, [.. Processes.RunningWithPids(c.Exe, c.Masks).Select(p => p.Pid)]))
        .Where(p => p.Pids.Count > 0).DistinctBy(p => p.Pids.Min())];

    /// <summary>После аварийного выхода отпустить их будет некому.</summary>
    public IReadOnlyList<string> StillFrozen => _incidents.FrozenNames;

    private static readonly TimeSpan VolumeAnswers = TimeSpan.FromSeconds(10);
    private readonly Dictionary<string, (long Since, Task Probe)> _probes = [];

    /// <summary>Отвечают ли тома: их потоки могут встать, а канал при этом работать.</summary>
    public bool Answers
    {
        get
        {
            lock (_probes)
            {
                var ok = true;
                foreach (var vault in _vaults.Where(v => v.Host is not null))
                {
                    // Прошлая проба ещё ждёт: вторую к ней не добавляем.
                    if (_probes.TryGetValue(vault.Config.Id, out var last) && !last.Probe.IsCompleted)
                    {
                        ok &= Environment.TickCount64 - last.Since < VolumeAnswers.TotalMilliseconds;
                        continue;
                    }

                    var mount = Mount(vault);
                    _probes[vault.Config.Id] = (Environment.TickCount64, Task.Factory.StartNew(
                        () => Directory.Exists(mount), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
                }

                return ok;
            }
        }
    }

    public IReadOnlyList<ProcessKey> Frozen => _incidents.Frozen;

    public GuardActionResult Accuse(ProcessKey process, DenialReason reason = DenialReason.KilledGuard) =>
        _incidents.Accuse(process, Environment.ProcessPath!, reason) ? GuardActionResult.Ok : new(false, GuardProblem.Unknown);

    // Завершение и копирование файла занимают до пары секунд, канал в это время не держим.
    public Task<GuardActionResult> ApplyAsync(ProcessKey process, UserDecision decision, CancellationToken ct = default) =>
        Task.Run(() => _incidents.Apply(process, decision), ct);

    public void Dispose()
    {
        _watch?.Dispose();
        _decoys.Dispose();
        lock (_gate)
        {
            _stopped = true;
            foreach (var vault in _vaults)
            {
                _plugins.Release(vault.Config.Id);
                vault.Code?.Dispose();
                Lower(vault);
            }
        }

        _incidents.Dispose();
    }
}
