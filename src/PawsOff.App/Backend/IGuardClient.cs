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
    event Action<DecoyInfo>? DecoysChanged;

    /// <summary>Службу просили или заставили снять охрану без PIN. Говорит об этом страж, мимо службы.</summary>
    event Action? Forged { add { } remove { } }

    /// <summary>Поиск программ закончился или изменился выбор.</summary>
    event Action<ProgramList>? ProgramsFound;

    ISafeClient Safe { get; }

    IQuarantineClient? Quarantine => null;

    void Start();

    Task<GuardActionResult> DecideAsync(Guid eventId, UserDecision decision);

    /// <summary>Искать программы заново. Ответ придёт в <see cref="ProgramsFound"/>.</summary>
    void FindPrograms();

    Task<GuardActionResult> GuardProgramAsync(string id);

    /// <summary>Программа переехала, сторожить её на новом месте.</summary>
    Task<GuardActionResult> KeepMoveAsync(string id);

    /// <summary>Рассказать службе о копиях, найденных на дисках. Новый список приходит раньше ответа.</summary>
    Task<GuardActionResult> AddPlacesAsync(IReadOnlyList<string> paths);

    /// <summary>Перестать сторожить программы: один PIN на все.</summary>
    Task<PinResult> SkipProgramsAsync(IReadOnlyList<string> ids, string pin);

    /// <summary>Признать плагины программы своими.</summary>
    Task<PinResult> TrustPluginsAsync(string id, IReadOnlyList<string> hashes, string pin);

    /// <summary>Стереть данные старой программы, на смену которой пришла новая.</summary>
    Task<PinResult> ClearDataAsync(string id, string pin);

    Task<GuardActionResult> PlaceDecoysAsync();
    Task<PinResult> RemoveDecoysAsync(string pin);

    Task<PinResult> SetPinAsync(string? oldPin, string newPin);

    /// <summary>Выключить охрану до перезагрузки или следующего запуска программы.</summary>
    Task<PinResult> PauseGuardAsync(string pin);
    Task<PinResult> NewRecoveryKeyAsync(string pin);
    Task<PinResult> ConfirmRecoveryKeyAsync(string key);
}
