using System.Text.Json.Serialization;
using PawsOff.Core;

namespace PawsOff.Ipc;

/// <summary>
/// Сообщения канала. Команды, открывающей доступ к данным, в протоколе нет и быть не должно.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(Hello), "hello")]
[JsonDerivedType(typeof(GetSnapshot), "getSnapshot")]
[JsonDerivedType(typeof(Decide), "decide")]
[JsonDerivedType(typeof(Welcome), "welcome")]
[JsonDerivedType(typeof(Snapshot), "snapshot")]
[JsonDerivedType(typeof(SnapshotEnd), "snapshotEnd")]
[JsonDerivedType(typeof(EventChanged), "event")]
[JsonDerivedType(typeof(ProgramChanged), "program")]
[JsonDerivedType(typeof(DecisionResult), "decisionResult")]
[JsonDerivedType(typeof(Error), "error")]
public abstract record IpcMessage;

// Приложение → служба.
public sealed record Hello : IpcMessage;
public sealed record GetSnapshot : IpcMessage;
public sealed record Decide(int RequestId, Guid EventId, UserDecision Decision) : IpcMessage;

// Служба → приложение.
public sealed record Welcome : IpcMessage;
/// <summary>Начало снимка; события идут следом по одному, чтобы не упереться в размер сообщения.</summary>
public sealed record Snapshot(IReadOnlyList<ProtectedProgramState> Programs, GuardSettings Settings) : IpcMessage;
public sealed record SnapshotEnd : IpcMessage;
public sealed record EventChanged(DenialEvent Event) : IpcMessage;
public sealed record ProgramChanged(ProtectedProgramState Program) : IpcMessage;
public sealed record DecisionResult(int RequestId, bool Success, string? Message) : IpcMessage;
public sealed record Error(ErrorCode Code, string Message) : IpcMessage;

public enum ErrorCode { BadMessage, VersionMismatch, NotAllowed }
