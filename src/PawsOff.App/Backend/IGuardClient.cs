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
    event Action<AccessState>? AccessChanged;
    event Action<SelfEvent>? SelfChanged;

    void Start();

    Task<GuardActionResult> DecideAsync(Guid eventId, UserDecision decision);

    Task<PinResult> SetPinAsync(string? oldPin, string newPin);

    /// <summary>Выключить охрану до перезагрузки или следующего запуска программы.</summary>
    Task<PinResult> PauseGuardAsync(string pin);
    Task<PinResult> NewRecoveryKeyAsync(string pin);
    Task<PinResult> ConfirmRecoveryKeyAsync(string key);
}
