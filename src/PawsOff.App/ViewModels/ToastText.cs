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
public enum ToastAction { Journal, SelfJournal, Guard, Mute, Unmute, Trust }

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
        SelfToast t => Self(t.Event, t.Broken, t.Again),
        FailedToast t => new()
        {
            IsBad = true,
            Title = t.Names is [var one] ? Loc.F("Toast_Failed", one) : Loc.F("Toast_FailedMany", string.Join(", ", t.Names)),
            Note = Loc.T(t.Problem is { } problem ? "Problem_" + problem : "Toast_Trying") + " "
                + (t.Names is [var name] ? Loc.F("Toast_Locked", name) : Loc.T("Toast_LockedMany")),
            Buttons = [new(ToastAction.Guard, Loc.T("Toast_Details"))],
        },
        StillFailedToast t => new()
        {
            IsBad = true,
            Title = t.Names is [var one] ? Loc.F("Toast_Still", one) : Loc.F("Toast_StillMany", string.Join(", ", t.Names)),
            Note = Loc.T("Toast_StillNote"),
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
        DecoyToast t => new() { Title = Loc.F("Toast_Decoy", t.Name), Note = Loc.T("Toast_DecoyNote") },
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
        _ => throw new ArgumentOutOfRangeException(nameof(toast)),
    };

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

    private static ToastView Self(SelfEvent e, bool broken, bool again)
    {
        var killed = e.Kind is SelfEventKind.Killed or SelfEventKind.WindowKilled;
        List<ToastRow> rows = [];
        if (e.By is { } by)
        {
            rows.Add(ToastRow.For(by.Path));
            if (by.Parent is { } parent)
                rows.Add(ToastRow.For(parent, Loc.T("Toast_StartedBy"), by.User is { } user ? Loc.F("Toast_As", EventText.Visible(user)) : ""));
        }

        return new()
        {
            IsHot = true,
            Title = Loc.T("Self_" + e.Kind),
            Rows = rows,
            Extra = !killed ? "" : e.By is null ? Loc.T("Toast_ByUnknown") : e.By.Parent is null ? Loc.T("Toast_ParentUnknown") : "",
            Note = (again ? Loc.F("Toast_At", e.LastTime.ToLocalTime().ToString("t", Loc.Culture)) + " " : "") + (killed ? Loc.T("Toast_" + e.Kind + (broken ? "Broken" : "")) + " " : "") + Loc.T(e.Kind == SelfEventKind.Forged ? "Toast_Forged" : "Toast_NotYou"),
            Buttons = [new(ToastAction.SelfJournal, Loc.T("Toast_Details"))],
        };
    }

    private static string Times(int count) => count > 1 ? Loc.N("Toast_Times", count) : "";
}
