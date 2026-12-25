namespace PawsOff.Core;

/// <summary>Closing: новых не пускаем, программы с открытыми файлами дописывают. Error: сейф есть, но папка не работает.</summary>
public enum SafeStatus { None, Closed, Closing, Open, Error }

/// <summary>Программа, которой человек разрешил сейф. Проводник туда входит и так.</summary>
/// <param name="Publisher">null, если файл без своей подписи: такие берём, только если менять их может один администратор.</param>
public sealed record SafeProgram(string Exe, string? Publisher, string? Product);

/// <summary>Файл, который сейчас правят, а если сейф закрывается, то и просто открытый.</summary>
public sealed record SafeBusy(string Program, string File);

/// <summary>Что окну надо знать о сейфе.</summary>
/// <param name="View">Папка, которую видит человек.</param>
/// <param name="Place">Где лежат зашифрованные файлы.</param>
/// <param name="Until">Когда закроется сам; null, если до блокировки экрана.</param>
/// <param name="OtherPhrase">Сейф завёрнут не нынешней фразой восстановления: его принесли с прошлой установки.</param>
/// <param name="Problem">Из <see cref="SafeProblem"/> или <see cref="GuardProblem"/>.</param>
public sealed record SafeInfo(SafeStatus Status, string? View = null, string? Place = null, DateTimeOffset? Until = null, bool OtherPhrase = false, string? Problem = null)
{
    public IReadOnlyList<SafeProgram> Programs { get; init; } = [];
    public IReadOnlyList<SafeBusy> Busy { get; init; } = [];
    /// <summary>Сколько файлов и папок открытого сейфа не прочиталось: в Проводнике их не видно.</summary>
    public int Unreadable { get; init; }
    /// <summary>Когда страж проверил сейф: сам после аварии (не успел закрыться, пропало питание или стража убили) или по просьбе.</summary>
    public DateTimeOffset? CheckedAt { get; init; }
    /// <summary>Проверяли по просьбе и все файлы, а не только менявшиеся перед аварией.</summary>
    public bool CheckedAll { get; init; }
    /// <summary>Идёт полная проверка: сколько процентов прочитано.</summary>
    public int? Checking { get; init; }
    /// <summary>Почему полная проверка не дошла до конца.</summary>
    public string? CheckProblem { get; init; }
    /// <summary>Сколько файлов при проверке не прочиталось и до сих пор не читается.</summary>
    public int Damaged { get; init; }
    /// <summary>Их имена. Пока сейф закрыт, список пуст: имена тоже зашифрованы.</summary>
    public IReadOnlyList<string> DamagedFiles { get; init; } = [];

    /// <summary>Записка, которую мы кладём к зашифрованным файлам. По ней свой сейф отличается от чужого хранилища Cryptomator.</summary>
    public const string ReadMe = "README Pawsoff.txt";

    public static SafeInfo None { get; } = new(SafeStatus.None);
}

/// <summary>Кто-то стучится. Exe null: человек зашёл в закрытый сейф. Иначе в открытый просится программа не из списка.</summary>
/// <param name="Problem">Почему добавить её нельзя; null, если можно.</param>
public sealed record SafeKnock(string? Exe = null, string? Publisher = null, string? Problem = null);

/// <summary>Почему не вышло. Окно переводит это в слова.</summary>
public static class SafeProblem
{
    public const string None = "NoSafe", Already = "SafeAlready", NotYours = "SafeNotYours", WrongPhrase = "SafeWrongPhrase",
        /// <summary>Место занято, системное или под охраной.</summary>
        BadPlace = "SafeBadPlace",
        /// <summary>Папку синхронизирует облако: оно пишет в неё само.</summary>
        Cloud = "SafeCloud",
        NotEmpty = "SafeNotEmpty",
        /// <summary>В сейфе ещё есть файлы, стирать его нельзя.</summary>
        HasFiles = "SafeHasFiles",
        /// <summary>По этому пути сейфа нет.</summary>
        NotSafe = "SafeNotSafe",
        Damaged = "SafeDamaged",
        /// <summary>Ключ этой Windows не подошёл, нужна фраза восстановления.</summary>
        NeedPhrase = "SafeNeedPhrase",
        /// <summary>Файлы сейфа ещё открыты.</summary>
        Busy = "SafeBusy",
        /// <summary>Дольше без PIN не продлеваю.</summary>
        Limit = "SafeLimit",
        /// <summary>Выполняет чужой код: пустить её значит пустить кого угодно.</summary>
        Runner = "SafeRunner",
        /// <summary>Без подписи и там, где её файл может подменить любая программа.</summary>
        Unsigned = "SafeUnsigned";
}

/// <summary>Чьё окно просит. Сейф открыт только программам этого человека в этом сеансе.</summary>
public readonly record struct SafeOwner(string Sid, int Session);

/// <summary>
/// Сейф со стороны стража. PIN к этому времени уже проверен. Ответ null значит «готово», иначе причина.
/// События приходят из любого потока, обработчик не должен ждать.
/// </summary>
public interface ISafe
{
    SafeInfo Info { get; }
    event Action<SafeInfo>? Changed;
    event Action<SafeKnock>? Knocked;

    /// <param name="old">В этой папке уже лежит сейф: открыть его фразой и взять себе.</param>
    string? Create(SafeOwner owner, string place, string view, string phrase, bool old);
    /// <param name="time">null: до блокировки экрана.</param>
    string? Open(SafeOwner owner, TimeSpan? time);
    string? Extend(TimeSpan more);
    void Close(string why);
    /// <summary>На каком языке подписать сейф этого человека в Проводнике.</summary>
    void Speak(string sid, bool russian);
    /// <summary>Перечитать все файлы. Ответ сразу, ход и итог в <see cref="Info"/>.</summary>
    string? CheckAll();
    void StopCheck();
    string? Allow(SafeOwner owner, string exe);
    string? Forbid(string exe);
    /// <summary>Перестать держать сейф. Файлы остаются зашифрованными на месте, поэтому сначала проверяем фразу.</summary>
    string? Forget(SafeOwner owner, string phrase);
    /// <summary>Стереть сейф, из которого всё забрали. Есть ли там файлы, страж смотрит сам, поэтому PIN не нужен.</summary>
    string? RemoveEmpty(SafeOwner owner);
}
