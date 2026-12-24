using PawsOff.Core;
using PawsOff.Core.Catalog;

namespace PawsOff.App.Backend;

/// <summary>Режим --demo: та же логика, что в службе, но внутри приложения и на выдуманных данных.</summary>
public sealed class LocalGuardClient : IGuardClient
{
    private readonly DemoGuard _guard;
    private readonly GuardHost _host;
    private readonly string _journalPath;
    private readonly string _accessPath;
    private readonly AccessGate _access;
    private readonly string _selfPath;
    private readonly string _choicesPath;
    private readonly ProgramRegistry _registry;

    public LocalGuardClient(string directory, TimeSpan? interval)
    {
        _guard = new DemoGuard(interval);
        _journalPath = Path.Combine(directory, $"journal-{Environment.ProcessId}.jsonl");
        _accessPath = Path.Combine(directory, $"access-{Environment.ProcessId}.json");
        _access = new AccessGate(_accessPath);
        _selfPath = Path.Combine(directory, $"self-{Environment.ProcessId}.jsonl");
        var self = new SelfJournal(new JournalFile<SelfEvent>(_selfPath));
        self.Changed += e => SelfChanged?.Invoke(e);
        _choicesPath = Path.Combine(directory, $"choices-{Environment.ProcessId}.json");
        _registry = new ProgramRegistry(_guard, _choicesPath, _ => DemoPrograms());
        _host = new GuardHost(_guard, new Journal(_journalPath), access: _access, self: self) { Registry = _registry };
        _host.EventChanged += e => EventChanged?.Invoke(e);
        _host.ProgramChanged += p => ProgramChanged?.Invoke(p);
    }

    public event Action<bool>? ConnectionChanged;
    public event Action<IReadOnlyList<ProtectedProgramState>, GuardSettings>? SnapshotStarted;
    public event Action<DenialEvent>? EventChanged;
    public event Action<ProtectedProgramState>? ProgramChanged;
    public event Action<AccessState>? AccessChanged;
    public event Action<SelfEvent>? SelfChanged;
    public event Action<ProgramList>? ProgramsFound;

    private const string User = "demo";

    /// <summary>Программы из настоящего каталога, места выдуманы.</summary>
    public static ScanResult DemoPrograms()
    {
        const string home = @"C:\Users\demo";
        var catalog = ProgramCatalog.Load().ToDictionary(p => p.Id);
        FoundProgram Found(string id, params string[] places) => new(catalog[id], null, [.. places.Select(p => new FoundData(p, FoundBy.UsualPlace))]);
        return new(
            [
                Found("telegram", home + @"\AppData\Roaming\Telegram Desktop\tdata", @"D:\Portable\Telegram\tdata"),
                Found("chrome", home + @"\AppData\Local\Google\Chrome\User Data"),
                Found("steam", @"C:\Program Files (x86)\Steam\config"),
                Found("obs", home + @"\AppData\Roaming\obs-studio"),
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
        var result = await AskAsync(() => _host.Skip(User, ids, pin));
        ProgramsFound?.Invoke(_registry.Get(User, fresh: false));
        return result;
    }

    public void Start()
    {
        ConnectionChanged?.Invoke(true);
        SnapshotStarted?.Invoke(_host.Programs, _host.Settings);
        AccessChanged?.Invoke(_access.State);
        _host.Start();
    }

    public void Emit() => _guard.Emit();

    public Task<GuardActionResult> DecideAsync(Guid eventId, UserDecision decision) =>
        _host.DecideAsync(eventId, decision);

    public Task<PinResult> SetPinAsync(string? oldPin, string newPin) => AskAsync(() => _access.SetPin(oldPin, newPin));
    public Task<PinResult> PauseGuardAsync(string pin) => AskAsync(() => _host.Pause(pin));
    public Task<PinResult> NewRecoveryKeyAsync(string pin) => AskAsync(() => _access.NewRecoveryKey(pin));
    public Task<PinResult> ConfirmRecoveryKeyAsync(string key) => AskAsync(() => _access.ConfirmRecoveryKey(key));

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
            File.Delete(_selfPath);
            File.Delete(_choicesPath);
        }
        catch (IOException)
        {
        }
    }
}
