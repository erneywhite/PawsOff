using PawsOff.Core;

namespace PawsOff.App.Backend;

/// <summary>Режим --demo: та же логика, что в службе, но внутри приложения и на выдуманных данных.</summary>
public sealed class LocalGuardClient : IGuardClient
{
    private readonly DemoGuard _guard;
    private readonly GuardHost _host;
    private readonly string _journalPath;

    public LocalGuardClient(string directory, TimeSpan? interval)
    {
        _guard = new DemoGuard(interval);
        _journalPath = Path.Combine(directory, $"journal-{Environment.ProcessId}.jsonl");
        _host = new GuardHost(_guard, new Journal(_journalPath));
        _host.EventChanged += e => EventChanged?.Invoke(e);
        _host.ProgramChanged += p => ProgramChanged?.Invoke(p);
    }

    public event Action<bool>? ConnectionChanged;
    public event Action<IReadOnlyList<ProtectedProgramState>, GuardSettings>? SnapshotStarted;
    public event Action<DenialEvent>? EventChanged;
    public event Action<ProtectedProgramState>? ProgramChanged;

    public void Start()
    {
        ConnectionChanged?.Invoke(true);
        SnapshotStarted?.Invoke(_host.Programs, _host.Settings);
        _host.Start();
    }

    public void Emit() => _guard.Emit();

    public Task<GuardActionResult> DecideAsync(Guid eventId, UserDecision decision) =>
        _host.DecideAsync(eventId, decision);

    public void Dispose()
    {
        _host.Dispose();
        try
        {
            File.Delete(_journalPath);
        }
        catch (IOException)
        {
        }
    }
}
