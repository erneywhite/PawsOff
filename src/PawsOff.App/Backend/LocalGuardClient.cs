using PawsOff.Core;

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

    public LocalGuardClient(string directory, TimeSpan? interval)
    {
        _guard = new DemoGuard(interval);
        _journalPath = Path.Combine(directory, $"journal-{Environment.ProcessId}.jsonl");
        _accessPath = Path.Combine(directory, $"access-{Environment.ProcessId}.json");
        _access = new AccessGate(_accessPath);
        _selfPath = Path.Combine(directory, $"self-{Environment.ProcessId}.jsonl");
        var self = new SelfJournal(new JournalFile<SelfEvent>(_selfPath));
        self.Changed += e => SelfChanged?.Invoke(e);
        _host = new GuardHost(_guard, new Journal(_journalPath), access: _access, self: self);
        _host.EventChanged += e => EventChanged?.Invoke(e);
        _host.ProgramChanged += p => ProgramChanged?.Invoke(p);
    }

    public event Action<bool>? ConnectionChanged;
    public event Action<IReadOnlyList<ProtectedProgramState>, GuardSettings>? SnapshotStarted;
    public event Action<DenialEvent>? EventChanged;
    public event Action<ProtectedProgramState>? ProgramChanged;
    public event Action<AccessState>? AccessChanged;
    public event Action<SelfEvent>? SelfChanged;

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
        }
        catch (IOException)
        {
        }
    }
}
