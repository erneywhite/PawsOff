using PawsOff.Core;

namespace PawsOff.App.ViewModels;

/// <summary>Строка «кто»: имя режется в середине, начало и расширение видны всегда.</summary>
public sealed record ToastRow(string Head, string Tail, string Before, string After, string Count, string Tip)
{
    private const int TailLength = 8;

    public static ToastRow For(string path, string before = "", string after = "", string count = "")
    {
        var name = EventText.Visible(EventText.FileName(path));
        var cut = Math.Max(0, name.Length - TailLength);
        // Не разрезать символ из двух половин.
        if (cut > 0 && char.IsLowSurrogate(name[cut]))
            cut--;
        return new(name[..cut], name[cut..], before, after, count, EventText.Visible(path));
    }

    public bool HasBefore => Before.Length > 0;
    public bool HasAfter => After.Length > 0;
    public bool HasCount => Count.Length > 0;
    public override string ToString() => string.Join(" ", new[] { Before, Head + Tail, After, Count }.Where(s => s.Length > 0));
}

/// <summary>Нажатие на кнопку уведомления.</summary>
public enum ToastAction { Journal, SelfJournal, Guard, Mute, Unmute, Trust, SafeOpen, SafeAllow, SafeMore, SafeClose, SafeDamage, Update, UpdateNews }

public sealed record ToastButton(ToastAction Action, string Text);

/// <summary>Готовый вид уведомления.</summary>
public sealed record ToastView
{
    private const int RowsShown = 3;

    public required string Title { get; init; }
    public required string Note { get; init; }
    public IReadOnlyList<ToastRow> Rows { get; init; } = [];

    /// <summary>Строка под именами: «и ещё 2» или чего не удалось узнать.</summary>
    public string Extra { get; init; } = "";
    public bool HasExtra => Extra.Length > 0;
    public IReadOnlyList<ToastButton> Buttons { get; init; } = [];
    public bool HasButtons => Buttons.Count > 0;

    /// <summary>Сейчас не защищено: красный заголовок, лапы нет.</summary>
    public bool IsBad { get; init; }
    public bool HasPaw => !IsBad;

    /// <summary>Сторожа пытались убрать, но охрана уже снова включена: жёлтая шапка.</summary>
    public bool IsHot { get; init; }

    /// <summary>Уйдёт само: внизу видно, сколько осталось.</summary>
    public bool HasTimer { get; init; }

    public static ToastView For(Toast toast) => Look(toast) with { HasTimer = ToastQueue.Seconds(toast) > 0 };

    private static ToastView Look(Toast toast) => toast switch
    {
        DeniedToast t => Denied(t),
        MutedToast t => new()
        {
            Title = Loc.T("Toast_Muted"), Rows = [ToastRow.For(t.Program.Path)], Note = Loc.T("Toast_MutedNote"),
            Buttons = [new(ToastAction.Unmute, Loc.T("Toast_Unmute"))],
        },
        GuardOnToast t => new()
        {
            Title = t.Name is { } name ? Loc.F("Toast_OnName", name) : Loc.T("Toast_On"), Note = Loc.T("Toast_OnNote"),
        },
        SelfToast { Attacks: [var one] } t => Self(one, t.Broken, t.Again),
        SelfToast t => Attacks(t),
        FailedToast t => new()
        {
            IsBad = true,
            Title = t.Names is [var one] ? Loc.F("Toast_Failed", one) : Loc.F("Toast_FailedMany", string.Join(", ", t.Names)),
            Note = Loc.T(t.Problem is { } problem ? "Problem_" + problem : "Toast_Trying") + " "
                + (t.Names is [var name] ? Loc.F("Toast_Locked", name) : Loc.T("Toast_LockedMany"))
                + (t.Attacks.Count == 0 ? "" : " " + Advice(t.Attacks, "Toast_Virus")),
            Rows = AttackRows(t.Attacks),
            Extra = MoreAttacks(t.Attacks),
            Buttons = t.Attacks.Count == 0 ? [new(ToastAction.Guard, Loc.T("Toast_Details"))]
                : [new(ToastAction.Guard, Loc.T("Toast_Details")), new(ToastAction.SelfJournal, Loc.T("Toast_Journal"))],
        },
        StillFailedToast t => new()
        {
            IsBad = true,
            Title = t.Names is [var one] ? Loc.F("Toast_Still", one) : Loc.F("Toast_StillMany", string.Join(", ", t.Names)),
            Note = Loc.T("Toast_StillNote"),
        },
        PluginToast { Plugins: [{ IsCode: true }] } t => new()
        {
            IsHot = true, Title = Loc.F("Toast_Code", t.Name), Rows = [ToastRow.For(t.Plugins[0].Path)], Note = Loc.F("Toast_CodeNote", t.Name),
            Buttons = [new(ToastAction.Trust, Loc.T("Code_Mine")), new(ToastAction.Guard, Loc.T("Toast_Details"))],
        },
        PluginToast t => new()
        {
            IsHot = true, Title = Loc.F(t.Plugins.Count == 1 ? "Toast_Plugin" : "Toast_Plugins", t.Name),
            Rows = [.. t.Plugins.Take(RowsShown).Select(p => ToastRow.For(p.Path))],
            Extra = t.Plugins.Count > RowsShown ? Loc.F("Toast_More", t.Plugins.Count - RowsShown) : "",
            Note = Loc.F(t.Plugins.Count == 1 ? "Toast_PluginNote" : "Toast_PluginsNote", t.Name),
            Buttons = [new(ToastAction.Trust, Loc.T(t.Plugins.Count == 1 ? "Plugin_Mine" : "Plugin_MineMany")), new(ToastAction.Guard, Loc.T("Toast_Details"))],
        },
        StaleToast t => new()
        {
            IsHot = true,
            Title = t.Names is [var one] ? Loc.F("Toast_Stale", one) : Loc.F("Toast_StaleMany", string.Join(", ", t.Names)),
            Note = Loc.T(t.Names.Count == 1 ? "Problem_Stale" : "Toast_StaleManyNote"),
            Buttons = [new(ToastAction.Guard, Loc.T("Toast_Details"))],
        },
        DecoyToast t => new() { Title = Loc.F("Toast_Decoy", t.Name), Rows = t.By is { } by ? [ToastRow.For(by)] : [], Note = Loc.T("Toast_DecoyNote") },
        LosesToast t => new()
        {
            IsHot = true, Title = Loc.F("Toast_Loses", t.Name), Note = Loc.T("Problem_Loses"),
            Buttons = [new(ToastAction.Guard, Loc.T("Toast_Details"))],
        },
        PlainStartToast => new()
        {
            IsHot = true, Title = Loc.T("Toast_Plain"), Note = Loc.T("Toast_PlainNote"),
            Buttons = [new(ToastAction.Guard, Loc.T("Toast_Details"))],
        },
        SafeSoonToast t => new()
        {
            IsHot = true, Title = Loc.F("Toast_SafeSoon", SafeViewModel.Clock(t.Until)), Rows = BusyRows(t.Busy), Extra = MoreBusy(t.Busy), Note = Loc.T("Toast_SafeSoonNote"),
            Buttons = [new(ToastAction.SafeMore, Loc.T("Toast_SafeMore")), new(ToastAction.SafeClose, Loc.T("Toast_SafeNow"))],
        },
        SafeLeftToast t => new()
        {
            IsHot = true, Title = Loc.T("Toast_SafeLeft"), Rows = BusyRows(t.Busy), Extra = MoreBusy(t.Busy), Note = Loc.T("Toast_SafeLeftNote"),
            Buttons = [new(ToastAction.SafeOpen, Loc.T("Toast_SafeOpen"))],
        },
        SafeCheckedToast { Damaged: 0 } t => new() { Title = Loc.T("Toast_SafeWhole"), Note = Loc.T(t.Asked ? "Toast_SafeWholeAskedNote" : "Toast_SafeWholeNote") },
        SafeCheckedToast { Files.Count: 0 } t => new()
        {
            IsHot = true, Title = Loc.F(t.Asked ? "Toast_SafeBad" : "Toast_SafeDamaged", t.Damaged), Note = Loc.T(t.Asked ? "Toast_SafeBadNote" : "Toast_SafeDamagedNote"),
            Buttons = [new(ToastAction.SafeDamage, Loc.T("Toast_SafeOpen"))],
        },
        SafeCheckedToast t => new()
        {
            IsHot = true, Title = Loc.F(t.Asked ? "Toast_SafeBad" : "Toast_SafeDamaged", t.Damaged), Rows = [.. t.Files.Take(RowsShown).Select(f => ToastRow.For(f))],
            Extra = t.Files.Count > RowsShown ? Loc.F("Toast_More", t.Files.Count - RowsShown) : "", Note = Loc.T("Toast_SafeDamagedListNote"),
            Buttons = [new(ToastAction.SafeDamage, Loc.T("SafeDamage_What"))],
        },
        SafeFailedToast t => new()
        {
            IsHot = true, Title = Loc.T("Toast_SafeFailed"), Note = SafeText.Problem(t.Problem) + " " + Loc.T("Toast_SafeFailedNote"),
            Buttons = [new(ToastAction.Guard, Loc.T("Toast_Details"))],
        },
        SafeProgramToast t => WantsSafe(t),
        UpdateToast t => new()
        {
            Title = Loc.F("Toast_Update", t.Version), Note = Loc.T("Toast_UpdateNote"),
            Buttons = [new(ToastAction.Update, Loc.T("Release_Install")), new(ToastAction.UpdateNews, Loc.T("Toast_UpdateNews"))],
        },
        _ => throw new ArgumentOutOfRangeException(nameof(toast)),
    };

    private static ToastRow[] BusyRows(IReadOnlyList<SafeBusy> busy) => [.. busy.Take(RowsShown).Select(b => ToastRow.For(b.File, after: EventText.Visible(EventText.FileName(b.Program))))];
    private static string MoreBusy(IReadOnlyList<SafeBusy> busy) => busy.Count > RowsShown ? Loc.F("Toast_More", busy.Count - RowsShown) : "";

    private static ToastView WantsSafe(SafeProgramToast t)
    {
        // Такую не добавить, и кнопка только обманула бы.
        var runner = t.Problem == SafeProblem.Runner || TheftSignsReader.IsRunner(t.Exe);
        return new()
        {
            Title = Loc.T("Toast_SafeProgram"), Rows = [ToastRow.For(t.Exe)],
            Note = t.Problem is { } problem && !runner ? SafeText.Problem(problem) : Loc.T(runner ? "Toast_SafeRunnerNote" : "Toast_SafeProgramNote") + (t.Publisher is null ? " " + Loc.T("Toast_SafeUnsigned") : ""),
            Buttons = runner || t.Problem is not null ? [] : [new(ToastAction.SafeAllow, Loc.T("Toast_SafeAllow"))],
        };
    }

    private static ToastView Denied(DeniedToast t)
    {
        var programs = t.Items.Select(i => i.Program.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        List<ToastButton> buttons = [new(ToastAction.Journal, Loc.T("Toast_Journal"))];
        if (t.Items is [var only] && ToastQueue.CanMute(only.Program))
            buttons.Add(new(ToastAction.Mute, Loc.T("Toast_Mute")));
        return new()
        {
            Title = t.Away ? Loc.T("Toast_Away")
                : t.Items is [var one] ? Loc.F("Toast_Denied", one.Target) : Loc.N("Toast_DeniedMany", programs),
            Rows = t.Items is [var single] && !t.Away
                ? [ToastRow.For(single.Program.Path, count: Times(single.Count))]
                : [.. t.Items.Take(RowsShown).Select(i => ToastRow.For(i.Program.Path, after: Loc.F("Toast_Into", i.Target), count: Times(i.Count)))],
            Extra = t.Items.Count > RowsShown ? Loc.F("Toast_More", t.Items.Count - RowsShown) : "",
            Note = Loc.T("Toast_DeniedNote"),
            Buttons = buttons,
        };
    }

    private static ToastView Attacks(SelfToast t)
    {
        var killed = t.Attacks.Any(a => a.Event.Kind == SelfEventKind.Killed);
        return new()
        {
            IsHot = true,
            Title = Loc.N("Toast_Attacks", t.Attacks.Sum(a => a.Count)),
            Rows = AttackRows(t.Attacks),
            Extra = MoreAttacks(t.Attacks),
            Note = (t.Again ? Loc.F("Toast_At", t.Attacks.Max(a => a.Event.LastTime).ToLocalTime().ToString("t", Loc.Culture)) + " " : "")
                + (t.Broken ? Loc.T("Toast_Broken") + " " : killed ? Loc.T("Toast_On") + ". " : "") + Advice(t.Attacks, "Toast_Forged"),
            Buttons = [new(ToastAction.SelfJournal, Loc.T("Toast_Details"))],
        };
    }

    private static string Advice(IReadOnlyList<Attack> attacks, string forged) =>
        Loc.T(attacks.Any(a => a.Event.Kind == SelfEventKind.Forged) ? forged : "Toast_NotYou");

    // Просьба без PIN значит, что вирус уже с правами администратора: она всегда первая. Дальше свежие.
    private static ToastRow[] AttackRows(IReadOnlyList<Attack> attacks) =>
    [
        .. attacks.OrderByDescending(a => a.Event.Kind == SelfEventKind.Forged).ThenByDescending(a => a.Event.LastTime).Take(RowsShown).Select(a =>
            a.Event.By is { } by ? ToastRow.For(by.Path, Loc.T($"Toast_Row{a.Event.Kind}By"), count: Times(a.Count))
                : new ToastRow("", "", Loc.T("Toast_Row" + a.Event.Kind), "", Times(a.Count), "")),
    ];

    private static string MoreAttacks(IReadOnlyList<Attack> attacks) => attacks.Count > RowsShown ? Loc.F("Toast_More", attacks.Count - RowsShown) : "";

    private static ToastView Self(Attack attack, bool broken, bool again)
    {
        var e = attack.Event;
        var killed = e.Kind is SelfEventKind.Killed or SelfEventKind.WindowKilled;
        List<ToastRow> rows = [];
        if (e.By is { } by)
        {
            rows.Add(ToastRow.For(by.Path, count: Times(attack.Count)));
            if (by.Parent is { } parent)
                rows.Add(ToastRow.For(parent, Loc.T("Toast_StartedBy"), by.User is { } user ? Loc.F("Toast_As", EventText.Visible(user)) : ""));
        }

        return new()
        {
            IsHot = true,
            Title = Loc.T("Self_" + e.Kind),
            Rows = rows,
            Extra = !killed ? "" : e.By is null ? Loc.T("Toast_ByUnknown") : e.By.Parent is null ? Loc.T("Toast_ParentUnknown") : "",
            Note = (again ? Loc.F("Toast_At", e.LastTime.ToLocalTime().ToString("t", Loc.Culture)) + " " : "") + (killed ? Loc.T("Toast_" + e.Kind + (broken ? "Broken" : "")) + " " : broken ? Loc.T("Toast_Broken") + " " : "") + Loc.T(e.Kind == SelfEventKind.Forged ? "Toast_Forged" : "Toast_NotYou"),
            Buttons = [new(ToastAction.SelfJournal, Loc.T("Toast_Details"))],
        };
    }

    private static string Times(int count) => count > 1 ? Loc.N("Toast_Times", count) : "";
}
