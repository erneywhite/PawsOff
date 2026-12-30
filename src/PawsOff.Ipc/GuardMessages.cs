using PawsOff.Core;

namespace PawsOff.Ipc;

// Служба → страж. Этот канал открыт только SYSTEM, окно в него не ходит.

public sealed record GuardAdd(int RequestId, GuardRequest Request) : IpcMessage;
/// <summary>Страж выполнит это, только если человек ввёл на это PIN (<see cref="Allow"/>), как и <see cref="GuardTrust"/> и паузу.</summary>
public sealed record GuardRemove(int RequestId, IReadOnlyList<string> Ids) : IpcMessage;
public sealed record GuardTrust(int RequestId, string Id, IReadOnlyList<string> Hashes) : IpcMessage;
/// <summary>Тоже только по PIN.</summary>
public sealed record GuardClear(int RequestId, string Id) : IpcMessage;
public sealed record GuardPause(int RequestId, bool Paused) : IpcMessage;
/// <summary>Убирает приманки тоже только по PIN.</summary>
public sealed record GuardDecoys(int RequestId, bool On) : IpcMessage;
public sealed record GuardApply(int RequestId, int Pid, DateTimeOffset StartTime, UserDecision Decision) : IpcMessage;
/// <summary>Отвечает ли страж.</summary>
public sealed record GuardPing(int RequestId) : IpcMessage;
/// <summary>Этот процесс завершил охрану или мешает ей: заморозить, если он без подписи.</summary>
public sealed record GuardAccuse(int RequestId, int Pid, DateTimeOffset StartTime, DenialReason Reason) : IpcMessage;
/// <summary>Разрешил ли это человек. Ничего не тратит.</summary>
public sealed record GuardAllowed(int RequestId, PinAction Action) : IpcMessage;
/// <summary>Окна, которые запустила служба: от других процессов страж PIN не примет.</summary>
public sealed record GuardWindows(int RequestId, IReadOnlyList<ProcessKey> Windows) : IpcMessage;

// Страж → служба.

/// <summary>Всё сразу: приходит при подключении и после каждого изменения, раньше ответа на просьбу.</summary>
public sealed record GuardState(
    IReadOnlyList<ProtectedProgramState> Programs, IReadOnlyList<VaultPlace> Vaults, GuardSettings Settings, AccessState Access, bool Paused,
    IReadOnlyList<ProcessKey> Frozen, DecoyInfo Decoys) : IpcMessage
{
    /// <summary>Человек разрешил заменить файлы программы: службе пора снять свою самозащиту.</summary>
    public bool Updating { get; init; }
}

public sealed record GuardDenied(DenialAttempt Attempt) : IpcMessage;
public sealed record GuardExited(int Pid, DateTimeOffset StartTime) : IpcMessage;
/// <param name="Since">Раньше этого времени прошлый страж не работал.</param>
/// <param name="Pid">Номер прошлого процесса стража, если его завершили: кто это сделал, выяснит служба.</param>
public sealed record GuardNote(SelfEventKind Kind, int? Pid, DateTimeOffset Since) : IpcMessage
{
    /// <summary>О какой программе запись, если она не о самом стороже.</summary>
    public string? Exe { get; init; }
}
/// <summary>Аварийный выход: папки вернулись на место, службе тоже пора остановиться.</summary>
public sealed record GuardEnded : IpcMessage;
