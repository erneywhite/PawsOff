namespace PawsOff.Core;

/// <summary>Что не вышло при аварийном выходе.</summary>
public enum RecoveryTrouble { Kept, Missing, OtherDisk, Rights, Settings, Autostart, Frozen, SafeCut, SafeRights, Unplaced }

/// <summary>Страж не знает языка человека, поэтому шлёт вид беды и пути, а словами её говорит команда.</summary>
/// <param name="Subject">Папка, программа, служба или файл.</param>
/// <param name="Place">Где пока лежат данные.</param>
/// <param name="Detail">Подробность для журнала.</param>
public sealed record RecoveryProblem(RecoveryTrouble Kind, string Subject, string Place = "", string Detail = "")
{
    /// <summary>Повторить команду имеет смысл. Оборванной записи и папке без хозяина повтор не поможет.</summary>
    public bool Again => Kind is not (RecoveryTrouble.SafeCut or RecoveryTrouble.Unplaced);

    public string Line => string.Join('\t', new[] { Kind.ToString(), Subject, Place }.Select(p => p.ReplaceLineEndings(" ").Replace('\t', ' ')));

    public static RecoveryProblem? Parse(string line) =>
        line.Split('\t') is [var kind, var subject, var place] && Enum.TryParse<RecoveryTrouble>(kind, out var known) ? new(known, subject, place) : null;

    public override string ToString() => $"{Kind}: {Subject}{(Place.Length > 0 ? $", данные в {Place}" : "")}{(Detail.Length > 0 ? $" ({Detail})" : "")}";
}
