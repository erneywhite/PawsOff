namespace PawsOff.Core;

/// <summary>Файл, который убрали с диска вместе с завершённой программой.</summary>
/// <param name="Path">Где лежал, а у возвращённого где лежит теперь.</param>
/// <param name="Time">Когда убрали.</param>
/// <param name="Returned">Файл вернули и попросили больше не замораживать. В карантине его нет, осталась запись.</param>
public sealed record QuarantinedFile(string Id, string Path, string Sha256, DateTimeOffset Time, long Size, bool Returned);

/// <summary>Почему не вышло. Окно переводит это в слова.</summary>
public static class QuarantineProblem
{
    /// <summary>Такой записи уже нет.</summary>
    public const string Gone = "QuarantineGone",
        /// <summary>Содержимое не то, что убирали.</summary>
        Damaged = "QuarantineDamaged",
        /// <summary>Папки нет или человеку нельзя в неё писать.</summary>
        Place = "QuarantinePlace",
        /// <summary>Вмешался антивирус.</summary>
        Virus = "QuarantineVirus",
        Failed = "QuarantineFailed";
}

/// <param name="Problem">Из <see cref="QuarantineProblem"/>; null, если вышло.</param>
/// <param name="Path">Куда лёг файл: имя могло быть занято.</param>
/// <param name="Forgot">Файл вернулся, а просьбу не замораживать записать не вышло.</param>
public sealed record QuarantineOutcome(string? Problem, string? Path = null, bool Forgot = false);

public interface IQuarantine
{
    /// <summary>Что показать этому человеку: своё и общее, новые сверху.</summary>
    /// <param name="sid">null, если не узнали, кто это: тогда только общее.</param>
    IReadOnlyList<QuarantinedFile> FilesOf(string? sid);
    event Action? Changed;

    /// <summary>Вернуть файл на диск. Вызывать только после верного PIN.</summary>
    /// <param name="folder">null: туда, где лежал.</param>
    /// <param name="calm">Больше не замораживать программу с таким содержимым. Доступа к файлам под охраной это не даёт.</param>
    QuarantineOutcome Return(SafeOwner owner, string id, string? folder, bool calm);

    /// <summary>Стереть файл, а у возвращённого забыть просьбу не замораживать.</summary>
    QuarantineOutcome Delete(string? sid, string id);
}
