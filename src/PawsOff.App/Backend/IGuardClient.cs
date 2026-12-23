using PawsOff.Core;

namespace PawsOff.App.Backend;

/// <summary>Откуда приложение берёт данные: служба по каналу или подставная охрана внутри себя.</summary>
public interface IGuardClient : IDisposable
{
    /// <summary>Связь появилась или пропала.</summary>
    event Action<bool>? ConnectionChanged;

    /// <summary>Начало полного снимка: прежние события надо забыть, следом придут все заново.</summary>
    event Action<IReadOnlyList<ProtectedProgramState>, GuardSettings>? SnapshotStarted;

    event Action<DenialEvent>? EventChanged;
    event Action<ProtectedProgramState>? ProgramChanged;

    void Start();

    Task<GuardActionResult> DecideAsync(Guid eventId, UserDecision decision);
}
