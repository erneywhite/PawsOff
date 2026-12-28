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
[JsonDerivedType(typeof(ClearData), "clearData")]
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
[JsonDerivedType(typeof(GuardClear), "guardClear")]
[JsonDerivedType(typeof(GuardPause), "guardPause")]
[JsonDerivedType(typeof(GuardDecoys), "guardDecoys")]
[JsonDerivedType(typeof(SetDecoys), "setDecoys")]
[JsonDerivedType(typeof(DecoysNow), "decoysNow")]
[JsonDerivedType(typeof(GuardApply), "guardApply")]
[JsonDerivedType(typeof(Allow), "allow")]
[JsonDerivedType(typeof(GuardAlarm), "guardAlarm")]
[JsonDerivedType(typeof(CreateSafe), "createSafe")]
[JsonDerivedType(typeof(OpenSafe), "openSafe")]
[JsonDerivedType(typeof(ExtendSafe), "extendSafe")]
[JsonDerivedType(typeof(CloseSafe), "closeSafe")]
[JsonDerivedType(typeof(SafeLanguage), "safeLanguage")]
[JsonDerivedType(typeof(CheckSafe), "checkSafe")]
[JsonDerivedType(typeof(AllowInSafe), "allowInSafe")]
[JsonDerivedType(typeof(ForbidInSafe), "forbidInSafe")]
[JsonDerivedType(typeof(ForgetSafe), "forgetSafe")]
[JsonDerivedType(typeof(RemoveEmptySafe), "removeEmptySafe")]
[JsonDerivedType(typeof(SafeAnswer), "safeAnswer")]
[JsonDerivedType(typeof(SafeNow), "safeNow")]
[JsonDerivedType(typeof(SafeKnocked), "safeKnocked")]
[JsonDerivedType(typeof(QuarantineNow), "quarantineNow")]
[JsonDerivedType(typeof(ReturnFile), "returnFile")]
[JsonDerivedType(typeof(DeleteFile), "deleteFile")]
[JsonDerivedType(typeof(QuarantineAnswer), "quarantineAnswer")]
[JsonDerivedType(typeof(MarkNow), "markNow")]
[JsonDerivedType(typeof(AskHello), "askHello")]
[JsonDerivedType(typeof(HelloNonce), "helloNonce")]
[JsonDerivedType(typeof(StartHello), "startHello")]
[JsonDerivedType(typeof(SetHello), "setHello")]
[JsonDerivedType(typeof(HelloNow), "helloNow")]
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
[JsonDerivedType(typeof(AskUpdate), "askUpdate")]
[JsonDerivedType(typeof(PrepareUpdate), "prepareUpdate")]
[JsonDerivedType(typeof(FinishUpdate), "finishUpdate")]
[JsonDerivedType(typeof(UpdateInfo), "updateInfo")]
[JsonDerivedType(typeof(AskRemoval), "askRemoval")]
[JsonDerivedType(typeof(RemovalInfo), "removalInfo")]
[JsonDerivedType(typeof(AllowRemoval), "allowRemoval")]
[JsonDerivedType(typeof(LiftGuard), "liftGuard")]
[JsonDerivedType(typeof(GuardLifted), "guardLifted")]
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
/// <summary>Стереть данные старой программы. Тоже только после <see cref="Allow"/>.</summary>
public sealed record ClearData(int RequestId, string Id) : IpcMessage;
/// <summary>Копии данных, которые окно нашло на дисках. Служба проверяет каждую сама. Перед ответом приходит новый список программ.</summary>
public sealed record AddPlaces(int RequestId, IReadOnlyList<string> Paths) : IpcMessage;
/// <summary>Программа переехала, и человек согласен сторожить её на новом месте. Отказ это <see cref="SkipPrograms"/> с PIN.</summary>
public sealed record KeepMove(int RequestId, string Id) : IpcMessage;

// Приложение → страж.
public sealed record SetPin(int RequestId, string? OldPin, string NewPin) : IpcMessage;
public sealed record NewRecoveryKey(int RequestId, string Pin) : IpcMessage, IConfirmed
{
    IpcMessage IConfirmed.With(string pin) => this with { Pin = pin };
}
public sealed record ConfirmRecoveryKey(int RequestId, string Key) : IpcMessage;
/// <summary>PIN вместе с тем, на что человек его ввёл.</summary>
public sealed record Allow(int RequestId, PinAction Action, string Pin) : IpcMessage, IConfirmed
{
    IpcMessage IConfirmed.With(string pin) => this with { Pin = pin };
}

/// <summary>Дай, что подписать. Ответ <see cref="HelloNonce"/> годится на одну просьбу.</summary>
public sealed record AskHello(int RequestId) : IpcMessage;
/// <summary>Включить Windows Hello: сначала PIN, потом ключ. Иначе Windows спрашивала бы лицо и при неверном PIN.</summary>
public sealed record StartHello(int RequestId, string Pin) : IpcMessage;
/// <param name="Key">null: выключить. На это PIN не нужен, он и остаётся единственным.</param>
public sealed record SetHello(int RequestId, byte[]? Key) : IpcMessage;

// Сейф окно просит у стража напрямую: служба не должна уметь его открыть, даже взломанная.
/// <param name="Old">В папке уже лежит сейф, открыть его фразой.</param>
public sealed record CreateSafe(int RequestId, string Pin, string Phrase, string Place, string View, bool Old) : IpcMessage;
/// <param name="Minutes">null: до блокировки экрана.</param>
public sealed record OpenSafe(int RequestId, string Pin, int? Minutes) : IpcMessage, IConfirmed
{
    IpcMessage IConfirmed.With(string pin) => this with { Pin = pin };
}
public sealed record ExtendSafe(int RequestId, int Minutes) : IpcMessage;
public sealed record CloseSafe(int RequestId) : IpcMessage;
/// <summary>На каком языке Windows у человека: на нём и подписан сейф в Проводнике. Страж работает от SYSTEM и сам этого не видит.</summary>
public sealed record SafeLanguage(bool Russian) : IpcMessage;
/// <param name="On">false: остановить проверку.</param>
public sealed record CheckSafe(int RequestId, bool On) : IpcMessage;
public sealed record AllowInSafe(int RequestId, string Pin, string Exe) : IpcMessage, IConfirmed
{
    IpcMessage IConfirmed.With(string pin) => this with { Pin = pin };
}
public sealed record ForbidInSafe(int RequestId, string Exe) : IpcMessage;
/// <summary>Перестать держать сейф, файлы остаются зашифрованными.</summary>
public sealed record ForgetSafe(int RequestId, string Pin, string Phrase) : IpcMessage, IConfirmed
{
    IpcMessage IConfirmed.With(string pin) => this with { Pin = pin };
}
/// <summary>Стереть сейф, в котором не осталось файлов.</summary>
public sealed record RemoveEmptySafe(int RequestId) : IpcMessage;

// Карантин тоже держит страж, и просят его напрямую.
/// <param name="Folder">null: туда, где файл лежал.</param>
/// <param name="Calm">Больше не замораживать.</param>
public sealed record ReturnFile(int RequestId, string Pin, string Id, string? Folder, bool Calm) : IpcMessage, IConfirmed
{
    IpcMessage IConfirmed.With(string pin) => this with { Pin = pin };
}
/// <summary>Без PIN: украсть удалением ничего нельзя.</summary>
public sealed record DeleteFile(int RequestId, string Id) : IpcMessage;

// Страж → приложение.
/// <param name="Problem">null, если всё вышло. Имеет смысл, только когда PIN верный.</param>
public sealed record SafeAnswer(int RequestId, PinResult Pin, string? Problem) : IpcMessage;
public sealed record SafeNow(SafeInfo Safe) : IpcMessage;
public sealed record SafeKnocked(SafeKnock Knock) : IpcMessage;
public sealed record QuarantineNow(IReadOnlyList<QuarantinedFile> Files) : IpcMessage;
public sealed record QuarantineAnswer(int RequestId, PinResult Pin, QuarantineOutcome? Outcome) : IpcMessage;
/// <summary>Служба просила снять охрану, а PIN на это никто не вводил.</summary>
public sealed record GuardAlarm : IpcMessage;

/// <summary>Личная метка для окон с PIN. Идёт только по каналу PIN: службе её знать незачем.</summary>
public sealed record MarkNow(int Mark) : IpcMessage;
public sealed record HelloNonce(int RequestId, byte[] Nonce) : IpcMessage;
/// <summary>Принимает ли страж Windows Hello от этого человека.</summary>
public sealed record HelloNow(bool On) : IpcMessage;

// Установщик → страж. Других просьб от него страж не принимает.

public sealed record AskUpdate(int RequestId) : IpcMessage;
/// <summary>
/// Дать заменить файлы программы. Папки остаются под охраной. Действует, пока установщик на связи: пропал, и
/// самозащита вернулась.
/// </summary>
public sealed record PrepareUpdate(int RequestId, string Pin) : IpcMessage;
/// <summary>Новые файлы на месте и работают. Самозащита возвращается.</summary>
public sealed record FinishUpdate(int RequestId) : IpcMessage;

/// <param name="NeedsPin">Настройка пройдена, и без PIN файлы не заменить.</param>
/// <param name="Open">Программы под охраной, которые сейчас запущены.</param>
/// <param name="SafeOpen">Сейф открыт: файлы в нём могут как раз писать.</param>
public sealed record UpdateInfo(int RequestId, bool NeedsPin, IReadOnlyList<OpenProgram> Open, bool SafeOpen = false) : IpcMessage;

// Удаление программы. Спрашивает та же версия, что стоит, поэтому менять эти сообщения можно.

public sealed record AskRemoval(int RequestId) : IpcMessage;
/// <param name="SafePlace">Где лежат зашифрованные файлы сейфа; null, если сейфа нет.</param>
public sealed record RemovalInfo(int RequestId, bool NeedsPin, IReadOnlyList<OpenProgram> Open, bool SafeOpen, string? SafePlace) : IpcMessage;
/// <summary>PIN на удаление. Сама охрана пока работает: сначала надо выйти из программ.</summary>
public sealed record AllowRemoval(int RequestId, string Pin) : IpcMessage;
/// <summary>Снять охрану насовсем и вернуть папки. Нужен принятый перед этим <see cref="AllowRemoval"/>, и хватает его на один раз.</summary>
public sealed record LiftGuard(int RequestId) : IpcMessage;
/// <param name="Problems">Строки <see cref="RecoveryProblem.Line"/>; null, если разрешения не было.</param>
public sealed record GuardLifted(int RequestId, IReadOnlyList<string>? Problems) : IpcMessage;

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
