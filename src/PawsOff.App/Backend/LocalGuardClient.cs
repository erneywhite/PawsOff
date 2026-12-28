using PawsOff.Core;
using PawsOff.Core.Catalog;

namespace PawsOff.App.Backend;

/// <summary>Режим --demo: та же логика, что в службе, но внутри приложения и на выдуманных данных.</summary>
public sealed class LocalGuardClient : IGuardClient, IProgramRestart
{
    private readonly DemoGuard _guard;
    private readonly GuardHost _host;
    private readonly string _journalPath;
    private readonly string _accessPath;
    private readonly AccessGate _access;
    private readonly DemoSafe _safe;
    private readonly DemoQuarantine _quarantine;
    private readonly string _selfPath;
    private readonly string _choicesPath;
    private readonly ProgramRegistry _registry;
    private readonly bool _moved;
    private volatile bool _hasMoved;

    /// <param name="empty">Как сразу после установки: под охраной ещё ничего нет, а Telegram запущен.</param>
    /// <param name="moved">Через пару секунд изобразить, что запущенный Telegram сменил папку.</param>
    public LocalGuardClient(string directory, TimeSpan? interval, bool empty = false, bool moved = false)
    {
        _moved = moved;
        _guard = new DemoGuard(interval);
        if (empty)
        {
            foreach (var program in _guard.Programs)
                _guard.Remove(program.Id);
            _guard.Opened.Add("telegram");
        }

        _journalPath = Path.Combine(directory, $"journal-{Environment.ProcessId}.jsonl");
        _accessPath = Path.Combine(directory, $"access-{Environment.ProcessId}.json");
        _access = new AccessGate(_accessPath);
        _safe = new DemoSafe(_access);
        _quarantine = new DemoQuarantine(_access);
        _selfPath = Path.Combine(directory, $"self-{Environment.ProcessId}.jsonl");
        var self = new SelfJournal(new JournalFile<SelfEvent>(_selfPath));
        self.Changed += e => SelfChanged?.Invoke(e);
        _choicesPath = Path.Combine(directory, $"choices-{Environment.ProcessId}.json");
        _registry = new ProgramRegistry(_guard, _choicesPath, _ => _hasMoved ? DemoPrograms(NewPlace) : DemoPrograms(),
            recognize: (_, path) => ProgramCatalog.Load().FirstOrDefault(p => p.Id == (path.EndsWith("tdata", StringComparison.Ordinal) ? "telegram" : "firefox")));
        _registry.Changed += user => ProgramsFound?.Invoke(_registry.Get(user, fresh: false));
        _host = new GuardHost(_guard, new Journal(_journalPath), access: _access, self: self) { Registry = _registry };
        _host.EventChanged += e => EventChanged?.Invoke(e);
        _host.ProgramChanged += p => ProgramChanged?.Invoke(p);
    }

    public ISafeClient Safe => _safe;
    public IQuarantineClient Quarantine => _quarantine;

    public event Action<bool>? ConnectionChanged;
    public event Action<IReadOnlyList<ProtectedProgramState>, GuardSettings>? SnapshotStarted;
    public event Action<DenialEvent>? EventChanged;
    public event Action<ProtectedProgramState>? ProgramChanged;
    public event Action<AccessState>? AccessChanged;
    public event Action<SelfEvent>? SelfChanged;
    public event Action<DecoyInfo>? DecoysChanged;
    public event Action<ProgramList>? ProgramsFound;

    private const string User = "demo", NewPlace = @"D:\Telegram\tdata";

    /// <summary>Программы из настоящего каталога, места выдуманы.</summary>
    public static ScanResult DemoPrograms(params string[] more)
    {
        const string home = @"C:\Users\demo";
        // Готов здесь один Telegram: иначе с каждой новой программой в каталоге менялись бы и демо, и снимки окна.
        var catalog = ProgramCatalog.Load().ToDictionary(p => p.Id, p => p with { Support = p.Id == "telegram" ? SupportState.Ready : SupportState.Planned });
        FoundProgram Found(string id, params string[] places) => new(catalog[id], id == "telegram" ? home + @"\AppData\Roaming\Telegram Desktop\Telegram.exe" : null, [.. places.Select(p => new FoundData(p, FoundBy.UsualPlace))]);
        return new(
            [
                Found("telegram", [home + @"\AppData\Roaming\Telegram Desktop\tdata", @"D:\Portable\Telegram\tdata", .. more]),
                Found("chrome", home + @"\AppData\Local\Google\Chrome\User Data"),
                Found("steam", @"C:\Program Files (x86)\Steam\config"),
                Found("chatterino", home + @"\AppData\Roaming\Chatterino2"),
                Found("ssh", home + @"\.ssh"),
                Found("claude-code", home + @"\.claude"),
                Found("filezilla", home + @"\AppData\Roaming\FileZilla"),
                Found("battlenet", home + @"\AppData\Roaming\Battle.net"),
                Found("epic", home + @"\AppData\Local\EpicGamesLauncher\Saved"),
            ],
            [
                new("Voxline Desk", "Tarn Audio s.r.o.", false, @"C:\Program Files\Voxline Desk"),
                new("SMX Panel Configuration and Update Utility (x64)", null, false, @"D:\Tools\SMX"),
                new("7-Zip", null, true), new("VLC media player", null, true), new("Notepad++", null, true),
            ]);
    }

    public void FindPrograms() => _ = Task.Run(() => ProgramsFound?.Invoke(_registry.Get(User, fresh: true)));

    public async Task<GuardActionResult> GuardProgramAsync(string id)
    {
        var result = await Task.Run(() => _registry.Guard(User, id));
        ProgramsFound?.Invoke(_registry.Get(User, fresh: false));
        return result;
    }

    public async Task<PinResult> SkipProgramsAsync(IReadOnlyList<string> ids, string pin)
    {
        var result = await AllowAsync(PinAction.Skip(ids), pin, () => _host.Skip(User, ids));
        ProgramsFound?.Invoke(_registry.Get(User, fresh: false));
        return result;
    }

    public Task<PinResult> TrustPluginsAsync(string id, IReadOnlyList<string> hashes, string pin) => AllowAsync(PinAction.Trust(id, hashes), pin, () => _host.Trust(id, hashes));

    public Task<PinResult> ClearDataAsync(string id, string pin) => AllowAsync(PinAction.Clear(id), pin, () => _host.Clear(id));

    private async Task MoveAsync()
    {
        _registry.Check(User, []);
        await Task.Delay(2000);
        _hasMoved = true;
        _guard.Opened.Add(_registry.Get(User, fresh: true).Programs.First(p => p.Places.Contains(NewPlace)).Id);
        _registry.Check(User, ["telegram"]);
    }

    public Task<GuardActionResult> KeepMoveAsync(string id) => Task.Run(() =>
    {
        _registry.KeepMove(User, id);
        ProgramsFound?.Invoke(_registry.Get(User, fresh: false));
        return GuardActionResult.Ok;
    });

    public Task<GuardActionResult> AddPlacesAsync(IReadOnlyList<string> paths) => Task.Run(() =>
    {
        _registry.Learn(User, paths);
        ProgramsFound?.Invoke(_registry.Get(User, fresh: false));
        return GuardActionResult.Ok;
    });

    /// <summary>Обход дисков понарошку: несколько секунд, одна копия и шесть ключей.</summary>
    public static async Task<DiskFindings> SweepAsync(IReadOnlyCollection<string> skip, IProgress<SweepState> progress, CancellationToken ct)
    {
        string[] drives = ["C:", "D:", "E:"];
        for (var i = 0; i <= 48; i++)
        {
            progress.Report(new([.. drives.Select((d, n) => (d, Math.Clamp(i / 16.0 - n, 0, 1)))], $@"{drives[Math.Min(i / 16, 2)]}\Archive\2019\Projects"));
            await Task.Delay(100, ct);
        }

        return DemoFindings;
    }

    public static DiskFindings DemoFindings { get; } = new(
        [(ProgramCatalog.Load().First(p => p.Id == "telegram"), @"E:\Backup 2023\Telegram\tdata"),
         (ProgramCatalog.Load().First(p => p.Id == "firefox"), @"E:\Backup 2023\Firefox\k3x1.default")],
        [
            new(@"C:\Users\demo\.ssh\id_ed25519", KeyKind.Ssh, true),
            new(@"C:\Users\demo\.ssh\id_rsa_old", KeyKind.Ssh, false),
            new(@"D:\Work\Servers\hetzner.ppk", KeyKind.Ssh, false),
            new(@"D:\Backup\Sites\2023\letsencrypt\live\shop\privkey.pem", KeyKind.Pem, false),
            new(@"E:\Archive\Old laptop\Users\User\Documents\Projects\Customer portal\infrastructure\secrets\deploy-key-for-the-staging-and-production-environments-2021-final.openssh", KeyKind.Ssh, true),
            new(@"D:\Old\Desktop\tectia_key", KeyKind.Ssh, null),
        ]);

    /// <summary>Перезапуск понарошку.</summary>
    public async Task<Action?> QuitAsync(ProgramCard card)
    {
        await Task.Delay(900);
        _guard.Close(card.Id);
        return () => { };
    }

    public bool Knows(ProgramCard card) => true;

    public void Start()
    {
        ConnectionChanged?.Invoke(true);
        SnapshotStarted?.Invoke(_host.Programs, _host.Settings);
        AccessChanged?.Invoke(_access.State);
        _host.DecoysChanged += d => DecoysChanged?.Invoke(d);
        DecoysChanged?.Invoke(_host.Decoys);
        _safe.Start();
        _quarantine.Start();
        _host.Start();
        if (_moved)
            _ = Task.Run(MoveAsync);
    }

    public void Emit() => _guard.Emit();

    public Task<GuardActionResult> DecideAsync(Guid eventId, UserDecision decision) =>
        _host.DecideAsync(eventId, decision);

    public Task<PinResult> SetPinAsync(string? oldPin, string newPin) => AskAsync(() => _access.SetPin(oldPin, newPin));
    public Task<GuardActionResult> PlaceDecoysAsync() => Task.Run(() => _host.SetDecoys(true));
    public Task<PinResult> RemoveDecoysAsync(string pin) => AllowAsync(PinAction.Decoys, pin, () => _host.SetDecoys(false));
    public Task<PinResult> PauseGuardAsync(string pin) => AllowAsync(PinAction.Pause, pin, _host.Pause);
    public Task<PinResult> NewRecoveryKeyAsync(string pin) => AskAsync(() => _access.NewRecoveryKey(pin));
    public Task<PinResult> ConfirmRecoveryKeyAsync(string key) => AskAsync(() => _access.ConfirmRecoveryKey(key));

    private Task<PinResult> AllowAsync(PinAction action, string pin, Func<GuardActionResult> act) => AskAsync(() =>
    {
        var result = _access.Allow(action, pin);
        return result.Outcome != PinOutcome.Ok || act().Success ? result : new(PinOutcome.Unavailable);
    });

    private async Task<PinResult> AskAsync(Func<PinResult> ask)
    {
        var result = await Task.Run(ask);
        AccessChanged?.Invoke(_access.State);
        return result;
    }

    public void Dispose()
    {
        _host.Dispose();
        try
        {
            File.Delete(_journalPath);
            File.Delete(_accessPath);
            File.Delete(_accessPath + ".bak");
            File.Delete(_selfPath);
            File.Delete(_choicesPath);
        }
        catch (IOException)
        {
        }
    }
}
