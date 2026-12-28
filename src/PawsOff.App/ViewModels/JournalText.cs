using System.Globalization;
using System.Text.RegularExpressions;
using PawsOff.Core;

namespace PawsOff.App.ViewModels;

/// <summary>Строка журнала. Равные по содержимому строки равны, поэтому список зря не перерисовывается.</summary>
public sealed record JournalRow(
    DenialEvent Event, string When, string Milliseconds, string Program, TheftSigns Signs, bool IsScale,
    string SignsText, string Target, string Files, string Signature, bool IsUnsigned, string Outcome, bool IsPending)
{
    public override string ToString() => $"{When}{Milliseconds}, {Program}, {SignsText}, {Target}, {Signature}, {Outcome}";
}

/// <summary>Строка журнала о самом стороже.</summary>
public sealed record SelfRow(Guid Id, DateTimeOffset Time, string When, string Milliseconds, string What, string Tip, string Count, string Answer, bool IsAttack)
{
    public override string ToString() => $"{When}{Milliseconds}, {What}, {Count}, {Answer}";
}

public sealed record SignLine(string Text, bool IsLit);

public sealed record MomentLine(string Time, string Text)
{
    public override string ToString() => $"{Time}, {Text}";
}

/// <summary>Тексты журнала: короткие, под ширину столбцов.</summary>
public sealed partial class EventText
{
    [GeneratedRegex(@"^[A-Z]:\\Users\\[^\\]+(?=\\|$)", RegexOptions.IgnoreCase)]
    private static partial Regex ProfileFolder();

    public JournalRow Row(DenialEvent e)
    {
        var signs = TheftSignsReader.Read(e);
        var count = TheftSignsReader.Count(signs);
        var (when, milliseconds) = Stamp(e.Time);
        return new(
            e,
            when,
            milliseconds,
            Visible(FileName(e.Process.ImagePath)),
            signs,
            count >= 3,
            count >= 3 ? Loc.F("Alert_SignsNumber", count) : ShortSigns(signs),
            Programs(e),
            // Список файлов обрывается на потолке, дальше точного числа нет.
            e.Files.Count >= DenialAggregator.MaxFiles ? e.Files.Count + "+" : e.Files.Count.ToString(Loc.Culture),
            e.Process.Publisher is { } publisher ? Visible(publisher) : Loc.T("Alert_NoSignature"),
            e.Process.Publisher is null,
            ShortOutcome(e),
            e.CanDecide);
    }

    public static SelfRow SelfRow(SelfEvent e)
    {
        var (when, milliseconds) = Stamp(e.LastTime);
        return new(e.Id, e.LastTime, when, milliseconds, SelfWhat(e), SelfDetails(e),
            e.Count > 1 ? e.Count.ToString(Loc.Culture) : "", Loc.T("SelfAnswer_" + e.Kind), e.IsAttack);
    }

    /// <summary>«Мою службу завершил taskkill.exe», а если виновник неизвестен, просто что случилось.</summary>
    public static string SelfWhat(SelfEvent e) =>
        e.By is { } by ? Loc.F($"Self_{e.Kind}By", Visible(FileName(by.Path))) : Loc.T("Self_" + e.Kind);

    /// <summary>То же с путём, родителем и пользователем.</summary>
    public static string SelfDetails(SelfEvent e)
    {
        if (e.By is not { } by)
            return e.Kind is SelfEventKind.Killed or SelfEventKind.WindowKilled
                ? SelfWhat(e) + "\n" + Loc.T("Self_ByUnknown")
                : SelfWhat(e);
        List<string> lines = [SelfWhat(e), Visible(by.Path)];
        if (by.Parent is { } parent)
            lines.Add(Loc.F("Self_ByParent", Visible(parent)));
        if (by.User is { } user)
            lines.Add(Loc.F("Self_ByUser", Visible(user)));
        return string.Join("\n", lines);
    }

    private static (string When, string Milliseconds) Stamp(DateTimeOffset time)
    {
        var local = time.ToLocalTime();
        return ($"{local.ToString(Loc.T("Format_Day"), Loc.Culture)}, {local.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}",
            local.ToString(".fff", CultureInfo.InvariantCulture));
    }

    /// <summary>День и время без секунд.</summary>
    public static string Minute(DateTimeOffset time)
    {
        var local = time.ToLocalTime();
        return $"{local.ToString(Loc.T("Format_Day"), Loc.Culture)}, {local.ToString("HH:mm", CultureInfo.InvariantCulture)}";
    }

    public static string ShortOutcome(DenialEvent e) => Loc.T("Outcome_" + e.Decision switch
    {
        UserDecision.None when e.Frozen => "Pending",
        // После перезапуска службы процесс уже не наш, замороженным его называть нельзя.
        UserDecision.KeepFrozen when !e.Frozen => "Denied",
        UserDecision.None => "Denied",
        _ => e.Decision.ToString(),
    });

    public string JournalTitle(DenialEvent e) =>
        Loc.F(e.Frozen || e.Decision != UserDecision.None ? "Journal_Pushed" : "Journal_Refused",
            TitleName(e.Process.ImagePath), Programs(e));

    public static IReadOnlyList<SignLine> SignList(DenialEvent e)
    {
        var signs = TheftSignsReader.Read(e);
        return [.. Enum.GetValues<TheftSigns>().Where(s => s != TheftSigns.None)
            .Select(s => new SignLine(Capital(Loc.T("Sign_" + s)), signs.HasFlag(s)))];
    }

    // Служба хранит время первой и последней попытки, время каждого файла не хранит.
    public IReadOnlyList<MomentLine> Moments(DenialEvent e)
    {
        var first = new MomentLine(Clock(e.Time), Loc.F("Journal_First", Visible(Short(e, e.Files[0]))));
        return e.Attempts <= 1 ? [first] : [first, new(Clock(e.LastTime), Loc.F("Journal_Last", e.Attempts))];
    }

    public static string Took(DenialEvent e) => e.Attempts <= 1 ? "" : Loc.F("Journal_Took", (e.LastTime - e.Time) switch
    {
        { TotalMilliseconds: < 1 } => Loc.F("Took_Ms", "<1"),
        { TotalSeconds: < 1 } t => Loc.F("Took_Ms", (int)t.TotalMilliseconds),
        { TotalMinutes: < 1 } t => Loc.F("Took_Sec", t.TotalSeconds.ToString("0.0", Loc.Culture)),
        var t => Loc.F("Took_Min", (int)t.TotalMinutes),
    });

    /// <summary>«сегодня, 18:05» для последнего отказа.</summary>
    public static string Day(DateTimeOffset time, DateTimeOffset now)
    {
        var local = time.ToLocalTime();
        var clock = local.ToString("HH:mm", CultureInfo.InvariantCulture);
        return (now.ToLocalTime().Date - local.Date).Days switch
        {
            0 => Loc.F("Day_Today", clock),
            1 => Loc.F("Day_Yesterday", clock),
            _ => $"{local.ToString(Loc.T("Format_Day"), Loc.Culture)}, {clock}",
        };
    }

    /// <summary>Папка профиля того, кто смотрит. null: не различать, чьи папки (демонстрация).</summary>
    public static string? Home { get; set; }

    /// <summary>
    /// Путь без имени пользователя: так короче, и его не видно на снимке экрана. Перед чужой папкой имя есть,
    /// иначе у двух учётных записей они выглядели бы одинаково.
    /// </summary>
    public static string ShortFolder(string path) => ShortFolder(path, Home);

    public static string ShortFolder(string path, string? home)
    {
        var profile = ProfileFolder().Match(path).Value;
        var name = Path.GetFileName(profile);
        // Общая папка, ничья.
        if (name.Equals("Public", StringComparison.OrdinalIgnoreCase))
            return Visible(path);
        return (home is null || profile.Length == 0 || profile.Equals(home, StringComparison.OrdinalIgnoreCase) ? "" : Visible(name) + ": ") + Shorten(path);
    }

    private static string Shorten(string path)
    {
        var text = ProfileFolder().Replace(path, "%UserProfile%");
        text = text.Replace(@"%UserProfile%\AppData\Roaming", "%AppData%", StringComparison.OrdinalIgnoreCase);
        return Visible(text.Replace(@"%UserProfile%\AppData\Local", "%LocalAppData%", StringComparison.OrdinalIgnoreCase));
    }

    private static string ShortSigns(TheftSigns signs) => signs == TheftSigns.None
        ? Loc.T("SignShort_None")
        : string.Join(", ", Enum.GetValues<TheftSigns>()
            .Where(s => s != TheftSigns.None && signs.HasFlag(s)).Select(s => Loc.T("SignShort_" + s)));

    private static string Capital(string text) => text.Length == 0 ? "" : char.ToUpper(text[0], Loc.Culture) + text[1..];
}
