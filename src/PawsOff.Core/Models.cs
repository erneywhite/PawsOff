namespace PawsOff.Core;

/// <summary>
/// Процесс опознаётся парой «номер + время запуска»: номер Windows может выдать другому.
/// </summary>
public readonly record struct ProcessKey(int Pid, DateTimeOffset StartTime);

/// <summary>Publisher — издатель из подписи файла, null значит «без подписи».</summary>
public sealed record ProcessInfo(int Pid, DateTimeOffset StartTime, string ImagePath, string? Publisher)
{
    public ProcessKey Key => new(Pid, StartTime);
}

public enum ProgramKind { Telegram, Discord, Browser, Ssh, Other, Messenger, Game, Mail, Wallet, PasswordManager, Remote, Developer, Streaming }

/// <summary>Состояние охраны одной программы.</summary>
public enum ProtectionStatus { Off, Observing, Protected, Error }

/// <summary>Причины, по которым охрана не включилась и о которых окно говорит своими словами. Остальные приходят текстом ошибки.</summary>
public static class GuardProblem
{
    /// <summary>Нет папки с данными: обычно отключён диск.</summary>
    public const string NoData = "NoData";
    /// <summary>WinFsp не установлен или повреждён.</summary>
    public const string NoDriver = "NoDriver";
    /// <summary>Программа открыта и держит свои файлы: закрою, когда из неё выйдут.</summary>
    public const string Running = "Running";
    /// <summary>Папку держит кто-то другой, перенести её пока нельзя.</summary>
    public const string Busy = "Busy";
    /// <summary>Диск не NTFS или съёмный: ни прав, ни ссылок на нём нет.</summary>
    public const string BadDisk = "BadDisk";
    /// <summary>Подпись программы не та, что в базе: под охраной она бы не открылась.</summary>
    public const string BadSignature = "BadSignature";
    /// <summary>Такой программы в списке уже нет.</summary>
    public const string Unknown = "Unknown";
    /// <summary>Настройки охраны не записались.</summary>
    public const string NotSaved = "NotSaved";
    /// <summary>Человек не согласился на то, без чего охраны не будет.</summary>
    public const string Declined = "Declined";
    /// <summary>Служба не достучалась до стража. Папки при этом закрыты: без него их не открыть никому.</summary>
    public const string NoGuard = "NoGuard";

    /// <summary>PIN вводили, но слишком давно: спросить ещё раз.</summary>
    public const string StalePin = "StalePin";

    public static readonly IReadOnlyList<string> All = [NoData, NoDriver, Running, Busy, BadDisk, BadSignature, Unknown, NotSaved, Declined, NoGuard];
}

public sealed record ProtectedProgramState(
    string Id,
    string Name,
    ProgramKind Kind,
    ProtectionStatus Status,
    string DataPath,
    string? ExpectedPublisher,
    string? Problem)
{
    /// <summary>Из-за этих плагинов программу не пускаем к её же файлам, пока человек не признает их своими.</summary>
    public IReadOnlyList<KnownModule> NewPlugins { get; init; } = [];

    /// <summary>Вход уже лежит в закрытой папке. Есть только у программ, которым для этого нужен параметр запуска.</summary>
    public bool HasLogin { get; init; }

    /// <summary>Программа открыта с тех пор, как стража не было: её файлы остались в прошлом томе, и новое в них не попадает.</summary>
    public bool Stale { get; init; }

    /// <summary>На смену программе пришла другая, а в папке этой ещё что-то лежит.</summary>
    public bool Leftovers { get; init; }

    /// <summary>
    /// Как называется программа, которая сейчас держит эти файлы, если это не она сама. Phoenix при запуске заходит и в
    /// папку старого Discord: без этого человека просили бы перезапустить обоих.
    /// </summary>
    public string? OpenAs { get; init; }

    /// <summary>Сетевой процесс браузера сидит в песочнице, до тома она не дотягивается, и входы на сайты пропадут.</summary>
    public bool LosesLogins { get; init; }

    /// <summary>Браузер стоит там, где его файлы может подменить любая программа.</summary>
    public bool Loose { get; init; }

    /// <summary>Плагины без подписи, которые пускаем.</summary>
    public IReadOnlyList<string> Plugins { get; init; } = [];
}

/// <summary>Плагин без подписи. Узнаём его по содержимому: путь подделать легко.</summary>
/// <param name="Hash">SHA-256; пусто, если файл не открылся.</param>
public sealed record KnownModule(string Path, string Hash)
{
    /// <summary>Не плагин, а код самой программы на Electron, и хеш тогда общий на все его файлы.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsCode => IsPart || Path.EndsWith(".asar", StringComparison.OrdinalIgnoreCase);

    /// <summary>Часть, которую программа докачивает отдельно, модуль Discord. Путь такой кончается на «\».</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsPart => Path.EndsWith('\\');

    /// <summary>Когда запомнили часть кода; у остального пусто.</summary>
    public DateTime? Since { get; init; }
}

/// <summary>Почему отказали. Порядок не менять: значения лежат в журнале.</summary>
public enum DenialReason { OtherProgram, BadSignature, StartedBeforeGuard, ForeignModule, WrongStart, KilledGuard, TookPipe, RiskyStart, OwnCopy, Decoy, ChangedCode, InnerProcess, AlteredCode }

public enum UserDecision { None, Quarantine, ReleaseWithoutAccess, KeepFrozen }

/// <summary>Одна попытка открыть один файл, как её сообщает охрана.</summary>
public sealed record DenialAttempt(
    DateTimeOffset Time,
    ProcessInfo Process,
    string ProgramId,
    string FilePath,
    DateTimeOffset FirstSeen,
    IReadOnlyList<ProcessInfo> Ancestry,
    bool Frozen,
    IReadOnlyList<string> Connections)
{
    /// <summary>Вместо программы, когда завершили саму охрану.</summary>
    public const string GuardItself = "Pawsoff";

    public DenialReason Reason { get; init; }

    /// <summary>Уточнение к причине: путь к чужой DLL, что не так с подписью.</summary>
    public string? Detail { get; init; }
}

/// <summary>Все отказы одного процесса, сведённые в одно событие.</summary>
public sealed record DenialEvent : IJournalEntry
{
    public required Guid Id { get; init; }

    /// <summary>Время первого отказа.</summary>
    public required DateTimeOffset Time { get; init; }

    public required DateTimeOffset LastTime { get; init; }
    public required ProcessInfo Process { get; init; }

    /// <summary>Идентификаторы программ под охраной, чьи файлы процесс пытался открыть.</summary>
    public required IReadOnlyList<string> ProgramIds { get; init; }

    /// <summary>Разные файлы; список ограничен, см. <see cref="DenialAggregator.MaxFiles"/>.</summary>
    public required IReadOnlyList<string> Files { get; init; }

    public required int Attempts { get; init; }

    /// <summary>Родители процесса, начиная с непосредственного.</summary>
    public required IReadOnlyList<ProcessInfo> Ancestry { get; init; }

    /// <summary>Когда служба впервые увидела этот файл программы.</summary>
    public required DateTimeOffset FirstSeen { get; init; }

    public required IReadOnlyList<string> Connections { get; init; }

    /// <summary>Охрана заморозила процесс. Только такие события ждут решения пользователя.</summary>
    public required bool Frozen { get; init; }

    public DenialReason Reason { get; init; }
    public string? Detail { get; init; }
    public bool ProcessGone { get; init; }
    public UserDecision Decision { get; init; }

    /// <summary>Ждёт решения: заморожен, и окончательного решения ещё нет.</summary>
    public bool CanDecide => Frozen && Decision is UserDecision.None or UserDecision.KeepFrozen;

    /// <summary>Дело не в файлах: мешал самой охране.</summary>
    public bool AgainstGuard => Reason is DenialReason.KilledGuard or DenialReason.TookPipe;

    /// <summary>По этому событию надо показать окно алерта.</summary>
    public bool NeedsAlert => Frozen && Decision == UserDecision.None;
}
