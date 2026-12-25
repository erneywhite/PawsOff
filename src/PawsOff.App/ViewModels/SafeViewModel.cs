using PawsOff.App.Backend;
using PawsOff.Core;

namespace PawsOff.App.ViewModels;

/// <summary>Чего человек хочет от сейфа и что нельзя сделать без отдельного окна.</summary>
public enum SafeWish { Create, Open, Show, AddProgram, Forget, Damage }

/// <summary>Программа, которой открыт сейф.</summary>
public sealed record SafeProgramRow(string Exe, string Name)
{
    public string RemoveName => Loc.F("Safe_ProgramRemove", Name);
    // Это читает экранный диктор.
    public override string ToString() => Name;
}

/// <summary>Сейф: полоса на вкладке «Охрана», строки в настройках и строка в меню у часов.</summary>
/// <param name="client">null в тестах и пока связи нет.</param>
public sealed class SafeViewModel(ISafeClient? client = null, Func<DateTimeOffset>? now = null) : ViewModelBase
{
    public const int MoreMinutes = 15;
    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.Now);
    private SafeInfo? _info;
    private string _message = "";

    public event Action<SafeWish>? Asked;

    /// <summary>Закрыл сам человек: рассказывать ему об этом незачем.</summary>
    public event Action? Closing;

    public SafeInfo? Info => _info;

    public void Set(SafeInfo? info)
    {
        var changed = info?.Status != _info?.Status;
        _info = info;
        if (changed)
            _message = "";
        Raise();
    }

    /// <summary>Прошло время: «ещё 12 мин» пора переписать.</summary>
    public void Tick()
    {
        if (_info is not { Status: SafeStatus.Open, Until: not null })
            return;
        Raise(nameof(StateText));
        Raise(nameof(IsLastMinutes));
    }

    public bool IsVisible => _info is not null;
    public bool Exists => _info is { Status: not SafeStatus.None };
    public string State => (_info?.Status ?? SafeStatus.None).ToString();
    public bool IsOpen => _info?.Status == SafeStatus.Open;
    public bool CanCreate => _info?.Status == SafeStatus.None;
    // При сбое тоже: страж заодно попробует поднять папку ещё раз и скажет, что мешает.
    // И пока закрывается: просмотрщик может держать файл сколько угодно, а человеку уже снова надо внутрь.
    public bool CanOpen => _info?.Status is SafeStatus.Closed or SafeStatus.Closing or SafeStatus.Error;
    public bool CanExtend => IsOpen && _info!.Until is not null;

    private int MinutesLeft => _info?.Until is { } until ? Math.Max(1, (int)Math.Ceiling((until - _now()).TotalMinutes)) : int.MaxValue;
    public bool IsLastMinutes => IsOpen && MinutesLeft <= 2;

    public static string Clock(DateTimeOffset time) => time.ToLocalTime().ToString("t", Loc.Culture);

    public string StateText => _info switch
    {
        null => "",
        { Status: SafeStatus.None } => Loc.T("Safe_None"),
        { Status: SafeStatus.Closed } => Loc.T("Safe_Closed"),
        { Status: SafeStatus.Closing, Busy: [var busy, ..] } => Loc.F("Safe_ClosingBusy", EventText.Visible(EventText.FileName(busy.Program))),
        { Status: SafeStatus.Closing } => Loc.T("Safe_Closing"),
        { Status: SafeStatus.Error } => Loc.T("Safe_Error"),
        { Until: { } until } => Loc.F("Safe_Until", Clock(until), MinutesLeft),
        _ => Loc.T("Safe_UntilLock"),
    };

    /// <summary>То, что не помещается: какая папка и почему не вышло.</summary>
    public string PathText => _message.Length > 0 ? _message : _info switch
    {
        { Status: SafeStatus.Error, Problem: var problem } => SafeText.Problem(problem),
        { Damaged: > 0 and var damaged } => Loc.F("Safe_Damaged", damaged),
        { Status: not SafeStatus.None, View: { } view } => EventText.ShortFolder(view),
        _ => "",
    };

    public bool HasMessage => _message.Length > 0 || _info is { Status: SafeStatus.Error } or { Damaged: > 0 };
    /// <summary>Рядом с этими словами нужна кнопка «Что делать».</summary>
    public bool HasDamage => _message.Length == 0 && _info is { Status: not SafeStatus.Error, Damaged: > 0 };
    public string Tip => Exists ? $"{_info!.View}\n{StateText}{(HasMessage ? "\n" + PathText : "")}" : StateText;

    /// <summary>Для подсказки значка у часов; пусто, если говорить не о чем.</summary>
    public string TrayText => _info switch
    {
        { Status: SafeStatus.Open, Until: { } until } => Loc.F("Tray_SafeUntil", Clock(until)),
        { Status: SafeStatus.Open } => Loc.T("Tray_SafeIsOpen"),
        _ => "",
    };

    /// <summary>Строка в меню у часов; null, если предложить нечего.</summary>
    public string? MenuText => _info switch
    {
        null => null,
        { Status: SafeStatus.None } => Loc.T("Tray_SafeCreate"),
        { Status: SafeStatus.Open, Until: { } until } => Loc.F("Tray_SafeClose", Clock(until)),
        { Status: SafeStatus.Open } => Loc.T("Tray_SafeCloseNow"),
        _ => Loc.T("Tray_SafeOpen"),
    };

    public void Menu()
    {
        if (IsOpen)
            Close();
        else
            Ask(CanCreate ? SafeWish.Create : SafeWish.Open);
    }

    public string PlaceNote => _info is not { Place: { } place } info ? "" : Loc.F("Safe_PlaceNote", place)
        + (info.OtherPhrase ? "\n" + Loc.T("Safe_OtherKey") : "")
        + (info.Unreadable > 0 ? "\n" + Loc.F("Safe_Unreadable", info.Unreadable) : "")
        + (info.DamagedFiles.Count > 0 ? "\n" + Loc.F("Safe_DamagedFiles", string.Join(", ", info.DamagedFiles.Take(5).Select(EventText.Visible))
            + (info.DamagedFiles.Count > 5 ? ", …" : "")) : "");

    public bool IsChecking => _info?.Checking is not null;
    // Папка сейфа не работает: читать нечего, а почему, сказано в полосе сейфа.
    public bool CanCheck => _info is { Status: not (SafeStatus.None or SafeStatus.Error) };
    public string CheckButton => Loc.T(IsChecking ? "Safe_CheckStop" : "Safe_CheckStart");

    public string CheckNote => _info switch
    {
        { Checking: { } percent } => Loc.F("Safe_CheckRuns", percent),
        { CheckProblem: { } problem } => Loc.F("Safe_CheckFailed", SafeText.Problem(problem)),
        { CheckedAll: true, CheckedAt: { } at } info => Loc.T("Safe_CheckNote") + "\n" + (info.Damaged > 0
            ? Loc.F("Safe_CheckBad", Day(at), info.Damaged) : Loc.F("Safe_CheckGood", Day(at))),
        _ => Loc.T("Safe_CheckNote"),
    };

    private static string Day(DateTimeOffset time) => time.ToLocalTime().ToString("g", Loc.Culture);

    public async void Check() => await DoAsync(c => c.CheckAsync(!IsChecking));

    public IReadOnlyList<SafeProgramRow> Programs => [.. (_info?.Programs ?? []).Select(p => new SafeProgramRow(p.Exe, SafeText.Name(p)))];

    public void Ask(SafeWish wish) => Asked?.Invoke(wish);

    public async void Close()
    {
        Closing?.Invoke();
        await DoAsync(c => c.CloseAsync());
    }

    /// <summary>Продлить. Дальше предела страж без PIN не пускает, тогда спрашиваем его.</summary>
    public async void Extend()
    {
        if (await DoAsync(c => c.ExtendAsync(MoreMinutes)) == SafeProblem.Limit)
        {
            Tell("");
            Ask(SafeWish.Open);
        }
    }

    public async void Forbid(string exe) => await DoAsync(c => c.ForbidAsync(exe));

    private async Task<string?> DoAsync(Func<ISafeClient, Task<SafeResult>> act)
    {
        if (client is null)
            return null;
        var result = await act(client);
        Tell(result.Success ? "" : SafeText.Refusal(result));
        return result.Problem;
    }

    private void Tell(string message)
    {
        _message = message;
        Raise(nameof(PathText));
        Raise(nameof(HasMessage));
        Raise(nameof(HasDamage));
    }
}

/// <summary>Слова о сейфе, общие для всех окон.</summary>
public static class SafeText
{
    // О сейфе часть причин звучит не так, как о программах.
    public static string Problem(string? problem) =>
        Loc.Resources.GetString("SafeProblem_" + (problem ?? GuardProblem.Unknown), Loc.Culture) ?? ProgramsViewModel.ProblemText(problem);

    public static string Refusal(SafeResult result) => result.Problem is { } problem ? Problem(problem) : Loc.T("Pin_Unavailable");

    /// <summary>Что скажем, прежде чем пустить программу в сейф. У Блокнота текст вкладок остаётся в его папке.</summary>
    public static string AllowNote(string exe) => Loc.T("Pin_SafeProgramNote")
        + (Path.GetFileName(exe).Equals("Notepad.exe", StringComparison.OrdinalIgnoreCase) ? "\n" + Loc.T("Pin_SafeNotepadNote") : "");

    // Страж хранит название вместе с именем файла: «Microsoft Edge|msedge.exe».
    public static string Name(SafeProgram program) => EventText.Visible(
        program.Product?.Split('|')[0] is { Length: > 0 } product ? product : Path.GetFileNameWithoutExtension(program.Exe));
}
