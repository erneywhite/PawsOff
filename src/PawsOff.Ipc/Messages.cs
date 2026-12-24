using System.Text.Json.Serialization;
using PawsOff.Core;

namespace PawsOff.Ipc;

/// <summary>
/// Сообщения каналов. Доступ к данным открывают только <see cref="PauseGuard"/>, <see cref="SkipPrograms"/> и <see cref="TrustPlugins"/>, и
/// только после <see cref="Allow"/>: PIN окно отдаёт стражу по отдельному каналу, служба его не видит.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(Hello), "hello")]
[JsonDerivedType(typeof(GetSnapshot), "getSnapshot")]
[JsonDerivedType(typeof(Decide), "decide")]
[JsonDerivedType(typeof(SetPin), "setPin")]
[JsonDerivedType(typeof(PauseGuard), "pauseGuard")]
[JsonDerivedType(typeof(NewRecoveryKey), "newRecoveryKey")]
[JsonDerivedType(typeof(ConfirmRecoveryKey), "confirmRecoveryKey")]
[JsonDerivedType(typeof(GetPrograms), "getPrograms")]
[JsonDerivedType(typeof(GuardProgram), "guardProgram")]
[JsonDerivedType(typeof(SkipPrograms), "skipPrograms")]
[JsonDerivedType(typeof(TrustPlugins), "trustPlugins")]
[JsonDerivedType(typeof(AddPlaces), "addPlaces")]
[JsonDerivedType(typeof(KeepMove), "keepMove")]
[JsonDerivedType(typeof(Programs), "programs")]
[JsonDerivedType(typeof(PinAnswer), "pinAnswer")]
[JsonDerivedType(typeof(Welcome), "welcome")]
[JsonDerivedType(typeof(Snapshot), "snapshot")]
[JsonDerivedType(typeof(SnapshotEnd), "snapshotEnd")]
[JsonDerivedType(typeof(EventChanged), "event")]
[JsonDerivedType(typeof(SelfChanged), "self")]
[JsonDerivedType(typeof(ProgramChanged), "program")]
[JsonDerivedType(typeof(DecisionResult), "decisionResult")]
[JsonDerivedType(typeof(Error), "error")]
[JsonDerivedType(typeof(GuardAdd), "guardAdd")]
[JsonDerivedType(typeof(GuardRemove), "guardRemove")]
[JsonDerivedType(typeof(GuardTrust), "guardTrust")]
[JsonDerivedType(typeof(GuardPause), "guardPause")]
[JsonDerivedType(typeof(GuardDecoys), "guardDecoys")]
[JsonDerivedType(typeof(SetDecoys), "setDecoys")]
[JsonDerivedType(typeof(DecoysNow), "decoysNow")]
[JsonDerivedType(typeof(GuardApply), "guardApply")]
[JsonDerivedType(typeof(Allow), "allow")]
[JsonDerivedType(typeof(GuardAlarm), "guardAlarm")]
[JsonDerivedType(typeof(GuardAllowed), "guardAllowed")]
[JsonDerivedType(typeof(GuardAccuse), "guardAccuse")]
[JsonDerivedType(typeof(GuardWindows), "guardWindows")]
[JsonDerivedType(typeof(GuardPing), "guardPing")]
[JsonDerivedType(typeof(AccessNow), "accessNow")]
[JsonDerivedType(typeof(GuardState), "guardState")]
[JsonDerivedType(typeof(GuardDenied), "guardDenied")]
[JsonDerivedType(typeof(GuardExited), "guardExited")]
[JsonDerivedType(typeof(GuardNote), "guardNote")]
[JsonDerivedType(typeof(GuardEnded), "guardEnded")]
public abstract record IpcMessage;

// Приложение → служба.
public sealed record Hello : IpcMessage;
public sealed record GetSnapshot : IpcMessage;
public sealed record Decide(int RequestId, Guid EventId, UserDecision Decision) : IpcMessage;
public sealed record PauseGuard(int RequestId) : IpcMessage;
/// <summary>Убрать приманки можно только после <see cref="Allow"/>.</summary>
public sealed record SetDecoys(int RequestId, bool On) : IpcMessage;
/// <summary>Поискать программы заново. Ответ приходит, когда поиск закончится.</summary>
public sealed record GetPrograms : IpcMessage;
/// <summary>Взять под охрану. Папку служба знает сама, поэтому здесь только имя из её же списка.</summary>
public sealed record GuardProgram(int RequestId, string Id) : IpcMessage;
public sealed record SkipPrograms(int RequestId, IReadOnlyList<string> Ids) : IpcMessage;
/// <summary>Человек признал плагины своими. Хеши те, что служба сама прислала в <see cref="ProgramChanged"/>.</summary>
public sealed record TrustPlugins(int RequestId, string Id, IReadOnlyList<string> Hashes) : IpcMessage;
/// <summary>Копии данных, которые окно нашло на дисках. Служба проверяет каждую сама. Перед ответом приходит новый список программ.</summary>
public sealed record AddPlaces(int RequestId, IReadOnlyList<string> Paths) : IpcMessage;
/// <summary>Программа переехала, и человек согласен сторожить её на новом месте. Отказ это <see cref="SkipPrograms"/> с PIN.</summary>
public sealed record KeepMove(int RequestId, string Id) : IpcMessage;

// Приложение → страж.
public sealed record SetPin(int RequestId, string? OldPin, string NewPin) : IpcMessage;
public sealed record NewRecoveryKey(int RequestId, string Pin) : IpcMessage;
public sealed record ConfirmRecoveryKey(int RequestId, string Key) : IpcMessage;
/// <summary>PIN вместе с тем, на что человек его ввёл.</summary>
public sealed record Allow(int RequestId, PinAction Action, string Pin) : IpcMessage;

// Страж → приложение.
/// <summary>Служба просила снять охрану, а PIN на это никто не вводил.</summary>
public sealed record GuardAlarm : IpcMessage;

// Служба → приложение.
public sealed record Welcome : IpcMessage;
/// <summary>Начало снимка; события идут следом по одному, чтобы не упереться в размер сообщения.</summary>
public sealed record Snapshot(IReadOnlyList<ProtectedProgramState> Programs, GuardSettings Settings, AccessState Access) : IpcMessage;
public sealed record SnapshotEnd : IpcMessage;
/// <summary>Задан ли PIN: служба могла ещё не знать этого, когда слала снимок.</summary>
public sealed record AccessNow(AccessState Access) : IpcMessage;
public sealed record DecoysNow(DecoyInfo Decoys) : IpcMessage;
public sealed record EventChanged(DenialEvent Event) : IpcMessage;
/// <summary>Запись о самом стороже: неверный PIN, попытка остановить службу.</summary>
public sealed record SelfChanged(SelfEvent Event) : IpcMessage;
public sealed record ProgramChanged(ProtectedProgramState Program) : IpcMessage;
public sealed record Programs(ProgramList List) : IpcMessage;
public sealed record DecisionResult(int RequestId, bool Success, string? Message) : IpcMessage;
public sealed record PinAnswer(int RequestId, PinResult Result, AccessState Access) : IpcMessage;
public sealed record Error(ErrorCode Code, string Message) : IpcMessage;

public enum ErrorCode { BadMessage, VersionMismatch, NotAllowed }
