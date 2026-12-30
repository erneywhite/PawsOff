using System.Globalization;
using System.Text;
using PawsOff.Core;

namespace PawsOff.App.ViewModels;

public sealed record Field(string Name, string Value)
{
    // Так строку называет программа чтения с экрана.
    public override string ToString() => $"{Name}: {Value}";
}

/// <summary>Превращает событие в текст для алерта, журнала и отчёта.</summary>
public sealed partial class EventText(Func<string, ProtectedProgramState?> findProgram)
{
    private const int FilesShown = 12;

    // Пути приходят с машины под Windows, разделитель всегда обратный слэш.
    public static string FileName(string path) => path.TrimEnd('\\') is var p ? p[(p.LastIndexOf('\\') + 1)..] : path;

    public string Programs(DenialEvent e) =>
        e.Reason == DenialReason.Decoy ? Loc.F("Decoy_Of", string.Join(", ", e.ProgramIds.Select(NameOf)))
        : string.Join(", ", e.ProgramIds.Select(id => findProgram(id)?.Name ?? id));

    private static readonly Lazy<Dictionary<string, string>> Names = new(() => Core.Catalog.ProgramCatalog.Load().ToDictionary(p => p.Id, p => p.Name));

    /// <summary>Программы, на месте которой стоит приманка, у человека нет: имя берём из каталога.</summary>
    public static string NameOf(string id) => Names.Value.GetValueOrDefault(id, id);

    /// <summary>Файл подписанного интерпретатора в карантин не уносим.</summary>
    public static bool KeepsFile(DenialEvent e) => e.Process.Publisher is not null && TheftSignsReader.IsRunner(e.Process.ImagePath);

    public string Risk(string id) => Loc.T("Risk_" + (findProgram(id)?.Kind ?? ProgramKind.Other));

    public static string Outcome(DenialEvent e) => e.Decision switch
    {
        UserDecision.None when e.Frozen => Loc.T("Decision_Pending"),
        UserDecision.None => Loc.T("Decision_Denied"),
        UserDecision.Quarantine when KeepsFile(e) => Loc.T("Decision_End"),
        _ => Loc.T("Decision_" + e.Decision),
    };

    public IReadOnlyList<Field> Fields(DenialEvent e)
    {
        var files = string.Join(Environment.NewLine, e.Files.Take(FilesShown));
        if (e.Files.Count > FilesShown)
            files += Environment.NewLine + "… +" + (e.Files.Count - FilesShown);

        return
        [
            new(Loc.T("Field_Program"), Programs(e)),
            new(Loc.T("Field_Process"), Describe(e.Process)),
            new(Loc.T("Field_Reason"), Loc.T("Reason_" + e.Reason) + (e.Detail is null ? "" : ": " + e.Detail)),
            new(Loc.T("Field_Path"), e.Process.ImagePath),
            new(Loc.T("Field_Publisher"), e.Process.Publisher ?? Loc.T("Field_Unsigned")),
            new(Loc.T("Field_FirstSeen"), Date(e.FirstSeen)),
            new(Loc.T("Field_Time"), Period(e)),
            new(Loc.T("Field_Attempts"), e.Attempts.ToString(Loc.Culture)),
            new(Loc.T("Field_Files"), files),
            new(Loc.T("Field_Ancestry"), e.Ancestry.Count == 0
                ? Loc.T("Field_NoData")
                : string.Join(Environment.NewLine, e.Ancestry.Select(p =>
                    $"{Describe(p)}, {p.Publisher ?? Loc.T("Field_Unsigned")}{Environment.NewLine}{p.ImagePath}"))),
            new(Loc.T("Field_Connections"), e.Connections.Count == 0
                ? Loc.T("Field_NoData") : string.Join(", ", e.Connections)),
        ];
    }

    /// <summary>Отчёт для копирования: имя пользователя и компьютера замазаны.</summary>
    public string Report(DenialEvent e, params string[] secretNames)
    {
        var report = new StringBuilder().AppendLine(Loc.T("Report_Title"));
        foreach (var field in Fields(e).Append(new Field(Loc.T("Field_Result"), Outcome(e))))
            report.AppendLine().AppendLine(field.Name + ":").AppendLine(field.Value);
        return Redactor.Redact(report.ToString(), secretNames);
    }

    // С миллисекундами: скрипт успевает обойти сотни файлов за доли секунды.
    private const string ClockFormat = "HH:mm:ss.fff";

    public static string Date(DateTimeOffset time)
    {
        var local = time.ToLocalTime();
        return local.ToString("d", Loc.Culture) + " " + Clock(local);
    }

    public static string Clock(DateTimeOffset time) => time.ToLocalTime().ToString(ClockFormat, CultureInfo.InvariantCulture);

    // Первая и последняя попытка: видно, за сколько программа обошла файлы.
    private static string Period(DenialEvent e) =>
        e.LastTime == e.Time ? Date(e.Time)
        : e.LastTime.ToLocalTime().Date == e.Time.ToLocalTime().Date ? $"{Date(e.Time)} – {Clock(e.LastTime)}"
        : $"{Date(e.Time)} – {Date(e.LastTime)}";

    private static string Describe(ProcessInfo p) =>
        Loc.F("Field_ProcessId", FileName(p.ImagePath), p.Pid, Clock(p.StartTime));
}
