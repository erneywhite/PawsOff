using System.Globalization;
using System.Windows;
using PawsOff.Core;

namespace PawsOff.App.ViewModels;

public enum PieceKind { Plain, Mark, Muted }

/// <summary>Кусок строки. Mark выделяет то, из-за чего горит палец на лапе.</summary>
public sealed record Piece(string Text, PieceKind Kind = PieceKind.Plain);

public sealed record AlertLine(IReadOnlyList<Piece> Pieces, int Level = 0, string Note = "")
{
    public Thickness Indent => new(Level * 12, 0, 0, 0);

    // Этот текст произносит программа чтения с экрана.
    public override string ToString() => string.Concat(Pieces.Select(p => p.Text)) + (Note.Length > 0 ? ", " + Note : "");
}

public sealed record AlertRow(string Name, bool IsCode, IReadOnlyList<AlertLine> Lines)
{
    public override string ToString() => Name + ": " + string.Join("; ", Lines);
}

/// <summary>Таблица алерта: те же данные, что в журнале, но коротко и с выделенными признаками.</summary>
public sealed partial class EventText
{
    private const int AlertFiles = 3;
    private const int TitleLength = 21;

    public IReadOnlyList<AlertRow> AlertRows(DenialEvent e)
    {
        var signs = TheftSignsReader.Read(e);
        return
        [
            new(Loc.T("Alert_File"), true, [new(PathPieces(e.Process.ImagePath))]),
            new(Loc.T("Alert_Signature"), false,
                [new([e.Process.Publisher is { } publisher ? new(Visible(publisher)) : new(Loc.T("Alert_NoSignature"), PieceKind.Mark)])]),
            new(Loc.T("Alert_Appeared"), false,
                [new([new(Ago(e.Time - e.FirstSeen, e.FirstSeen), signs.HasFlag(TheftSigns.JustAppeared) ? PieceKind.Mark : PieceKind.Plain)])]),
            new(Loc.T("Alert_StartedBy"), true, Chain(e)),
            // Завершил охрану: файлов он не просил.
            .. e is { Reason: DenialReason.Decoy, Detail: { } line } ? [new(Loc.T("Alert_Command"), true, [new([new(Visible(line))])])] : Array.Empty<AlertRow>(),
            .. e.AgainstGuard ? Array.Empty<AlertRow>() :
            [
                new(Loc.T("Alert_Wanted"), true, Wanted(e)),
                .. e.Reason == DenialReason.Decoy ? Array.Empty<AlertRow>() : [new(Loc.T("Alert_Risk"), false, [.. e.ProgramIds.Select(ShortRisk).Distinct().Select(r => new AlertLine([new(r)]))])],
            ],
            new(Loc.T("Alert_Connections"), true, e.Connections.Count == 0
                ? [new([new(Loc.T("Alert_NoConnections"))])]
                : [.. e.Connections.Select(c => new AlertLine([new(c)]))]),
            // Своя программа, которой отказали: без причины человек решит, что сломалась охрана.
            .. e.Reason == DenialReason.OtherProgram || e.AgainstGuard ? Array.Empty<AlertRow>()
                : [new(Loc.T("Alert_Reason"), false, [new([new(Loc.T("Reason_" + e.Reason) + (e.Detail is null || e.Reason == DenialReason.Decoy ? "" : ": " + Visible(e.Detail)))])])],
        ];
    }

    /// <summary>Словами: при одном-двух признаках «1 из 5» выглядело бы как «почти безопасно».</summary>
    public static string SignWords(TheftSigns signs)
    {
        var words = string.Join(", ", Enum.GetValues<TheftSigns>()
            .Where(s => s != TheftSigns.None && signs.HasFlag(s)).Select(s => Loc.T("Sign_" + s)));
        return Capital(words);
    }

    /// <summary>Имя файла для заголовка: длинное сокращается в середине, чтобы было видно расширение.</summary>
    public static string TitleName(string path)
    {
        var name = Visible(FileName(path));
        return name.Length <= TitleLength ? name : name[..11] + "…" + name[^9..];
    }

    // Невидимые знаки вроде поворота текста справа налево маскируют «exe» под «txt».
    internal static string Visible(string text) => string.Concat(text.Select(c =>
        char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format ? '\uFFFD' : c));

    private static Piece[] PathPieces(string path)
    {
        if (TheftSignsReader.DropFolder(path) is not { } folder)
            return [new(Visible(path))];
        return [new(Visible(path[..folder.Start])), new(path[folder], PieceKind.Mark), new(Visible(path[folder.End..]))];
    }

    private static string Ago(TimeSpan age, DateTimeOffset time) => age switch
    {
        { TotalMinutes: < 1 } => Loc.T("Ago_Now"),
        { TotalHours: < 1 } => Loc.F("Ago_Minutes", (int)age.TotalMinutes),
        { TotalDays: < 1 } => Loc.F("Ago_Hours", (int)age.TotalHours),
        _ => time.ToLocalTime().ToString("d", Loc.Culture),
    };

    private static AlertLine[] Chain(DenialEvent e)
    {
        var chain = e.Ancestry.Reverse().Append(e.Process).ToArray();
        return [.. chain.Select((p, level) =>
        {
            var pieces = new List<Piece>();
            if (level > 0)
                pieces.Add(new("└ ", PieceKind.Muted));
            pieces.Add(new(Visible(FileName(p.ImagePath)),
                TheftSignsReader.IsScriptHost(p.ImagePath) ? PieceKind.Mark : PieceKind.Plain));
            if (level == chain.Length - 1)
                pieces.Add(new(" " + Loc.F(e.ProcessGone ? "Alert_PidGone" : e.Frozen ? "Alert_PidFrozen" : "Alert_Pid", p.Pid), PieceKind.Muted));
            return new AlertLine(pieces, level);
        })];
    }

    private AlertLine[] Wanted(DenialEvent e)
    {
        var files = e.Files.OrderByDescending(TheftSignsReader.IsLoginKey).ToArray();
        var lines = files.Take(AlertFiles).Select(f => new AlertLine(
            [new(Visible(Short(e, f)), TheftSignsReader.IsLoginKey(f) ? PieceKind.Mark : PieceKind.Plain)],
            Note: Loc.T("Alert_Refused"))).ToList();
        if (files.Length > AlertFiles)
            lines.Add(new([new(Loc.F("Alert_MoreFiles", files.Length - AlertFiles))], Note: Loc.T("Alert_Refused")));
        return [.. lines];
    }

    // Папка данных и так ясна из заголовка: оставляем её имя и путь внутри.
    private string Short(DenialEvent e, string file)
    {
        foreach (var data in e.ProgramIds.Select(id => findProgram(id)?.DataPath.TrimEnd('\\')))
        {
            if (data is not null && file.StartsWith(data + '\\', StringComparison.OrdinalIgnoreCase))
                return file[(data.LastIndexOf('\\') + 1)..];
        }

        return file;
    }

    // Первое предложение говорит, чем грозит; советы на случай утечки видны на вкладке «Охрана».
    public string ShortRisk(string id)
    {
        var text = Risk(id);
        var end = text.IndexOf(". ", StringComparison.Ordinal);
        return end < 0 ? text.TrimEnd('.') : text[..end];
    }
}
