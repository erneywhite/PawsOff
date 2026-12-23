using System.Text.Json.Serialization;
using PawsOff.Core;

namespace PawsOff.Ipc;

/// <summary>
/// Сообщения канала. Доступ к данным открывает только <see cref="PauseGuard"/>, и только
/// с верным PIN: проверяет его служба, она же считает попытки.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(Hello), "hello")]
[JsonDerivedType(typeof(GetSnapshot), "getSnapshot")]
[JsonDerivedType(typeof(Decide), "decide")]
[JsonDerivedType(typeof(SetPin), "setPin")]
[JsonDerivedType(typeof(PauseGuard), "pauseGuard")]
[JsonDerivedType(typeof(NewRecoveryKey), "newRecoveryKey")]
[JsonDerivedType(typeof(ConfirmRecoveryKey), "confirmRecoveryKey")]
[JsonDerivedType(typeof(PinAnswer), "pinAnswer")]
[JsonDerivedType(typeof(Welcome), "welcome")]
[JsonDerivedType(typeof(Snapshot), "snapshot")]
[JsonDerivedType(typeof(SnapshotEnd), "snapshotEnd")]
[JsonDerivedType(typeof(EventChanged), "event")]
[JsonDerivedType(typeof(SelfChanged), "self")]
[JsonDerivedType(typeof(ProgramChanged), "program")]
[JsonDerivedType(typeof(DecisionResult), "decisionResult")]
[JsonDerivedType(typeof(Error), "error")]
public abstract record IpcMessage;

// Приложение → служба.
public sealed record Hello : IpcMessage;
public sealed record GetSnapshot : IpcMessage;
public sealed record Decide(int RequestId, Guid EventId, UserDecision Decision) : IpcMessage;
public sealed record SetPin(int RequestId, string? OldPin, string NewPin) : IpcMessage;
public sealed record PauseGuard(int RequestId, string Pin) : IpcMessage;
public sealed record NewRecoveryKey(int RequestId, string Pin) : IpcMessage;
public sealed record ConfirmRecoveryKey(int RequestId, string Key) : IpcMessage;

// Служба → приложение.
public sealed record Welcome : IpcMessage;
/// <summary>Начало снимка; события идут следом по одному, чтобы не упереться в размер сообщения.</summary>
public sealed record Snapshot(IReadOnlyList<ProtectedProgramState> Programs, GuardSettings Settings, AccessState Access) : IpcMessage;
public sealed record SnapshotEnd : IpcMessage;
public sealed record EventChanged(DenialEvent Event) : IpcMessage;
/// <summary>Запись о самом стороже: неверный PIN, попытка остановить службу.</summary>
public sealed record SelfChanged(SelfEvent Event) : IpcMessage;
public sealed record ProgramChanged(ProtectedProgramState Program) : IpcMessage;
public sealed record DecisionResult(int RequestId, bool Success, string? Message) : IpcMessage;
public sealed record PinAnswer(int RequestId, PinResult Result, AccessState Access) : IpcMessage;
public sealed record Error(ErrorCode Code, string Message) : IpcMessage;

public enum ErrorCode { BadMessage, VersionMismatch, NotAllowed }
