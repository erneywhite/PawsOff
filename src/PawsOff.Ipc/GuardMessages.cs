using PawsOff.Core;

namespace PawsOff.Ipc;

// Служба → страж. Этот канал открыт только SYSTEM, окно в него не ходит.

public sealed record GuardAdd(int RequestId, GuardRequest Request) : IpcMessage;
/// <summary>Страж выполнит это только вскоре после верного <see cref="CheckPin"/>, как и <see cref="GuardTrust"/> и паузу.</summary>
public sealed record GuardRemove(int RequestId, string Id) : IpcMessage;
public sealed record GuardTrust(int RequestId, string Id, IReadOnlyList<string> Hashes) : IpcMessage;
public sealed record GuardPause(int RequestId, bool Paused) : IpcMessage;
public sealed record GuardApply(int RequestId, int Pid, DateTimeOffset StartTime, UserDecision Decision) : IpcMessage;
public sealed record CheckPin(int RequestId, string Pin) : IpcMessage;

// Страж → служба.

/// <summary>Всё сразу: приходит при подключении и после каждого изменения, раньше ответа на просьбу.</summary>
public sealed record GuardState(
    IReadOnlyList<ProtectedProgramState> Programs, IReadOnlyList<VaultPlace> Vaults, GuardSettings Settings, AccessState Access, bool Paused) : IpcMessage;
public sealed record GuardDenied(DenialAttempt Attempt) : IpcMessage;
public sealed record GuardExited(int Pid, DateTimeOffset StartTime) : IpcMessage;
/// <param name="Pid">Номер прошлого процесса стража, если его завершили: кто это сделал, выяснит служба.</param>
public sealed record GuardNote(SelfEventKind Kind, int? Pid) : IpcMessage;
/// <summary>Аварийный выход: папки вернулись на место, службе тоже пора остановиться.</summary>
public sealed record GuardEnded : IpcMessage;
