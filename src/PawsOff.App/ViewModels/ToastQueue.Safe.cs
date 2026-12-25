using PawsOff.Core;

namespace PawsOff.App.ViewModels;

/// <summary>В открытый сейф просится программа, которой человек его не разрешал.</summary>
public sealed record SafeProgramToast(string Exe, string? Publisher, string? Problem = null) : Toast;

/// <summary>Сейф вот-вот закроется, а в нём ещё пишут файлы.</summary>
public sealed record SafeSoonToast(DateTimeOffset Until, IReadOnlyList<SafeBusy> Busy) : Toast;

/// <summary>Сейф закрылся сам, пока в нём правили файлы.</summary>
public sealed record SafeLeftToast(IReadOnlyList<SafeBusy> Busy) : Toast;

public sealed record SafeFailedToast(string? Problem) : Toast;

/// <summary>Страж перечитал сейф: сам, потому что тот не успел закрыться, или по просьбе.</summary>
/// <param name="Files">Что испорчено; пусто, пока сейф закрыт.</param>
public sealed record SafeCheckedToast(int Damaged, IReadOnlyList<string> Files, bool Asked = false) : Toast;

public sealed partial class ToastQueue
{
    public static readonly TimeSpan SafeWarning = TimeSpan.FromMinutes(2);

    private SafeInfo? _safe;
    private SafeSoonToast? _soon;
    private SafeLeftToast? _safeLeft;
    private SafeFailedToast? _safeFailed;
    private readonly List<SafeProgramToast> _wanting = [];
    private readonly HashSet<string> _wanted = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<SafeBusy> _written = [];
    private TimeSpan? _safeBrokenAt;
    private DateTimeOffset? _warned;
    private SafeCheckedToast? _checked;
    // Имена показываем один раз, когда сейф откроют.
    private DateTimeOffset? _listed;

    /// <summary>О какой проверке уже рассказали.</summary>
    public DateTimeOffset? CheckTold { get; set; }
    public event Action<DateTimeOffset>? CheckTelling;

    private bool _closedByHand, _toldBroken;

    /// <summary>Сейф закрывает сам человек: рассказывать ему об этом незачем.</summary>
    public void SafeClosing() => _closedByHand = true;

    /// <summary>Звать и при переменах, и раз в секунду, пока сейф открыт или сломан.</summary>
    public void Safe(SafeInfo? info, DateTimeOffset now)
    {
        var before = _safe;
        _safe = info;
        if (info is null)
            return;
        if (info.Status == SafeStatus.Open)
        {
            if (before?.Status != SafeStatus.Open)
            {
                _closedByHand = false;
                _wanted.Clear();
                _safeLeft = null;
            }

            _written = info.Busy;
        }
        else if (before?.Status == SafeStatus.Open)
        {
            _wanting.Clear();
            if (!_closedByHand && _written.Count > 0 && info.Status is SafeStatus.Closing or SafeStatus.Closed)
                _safeLeft = new(_written);
        }

        Warn(info, now);
        Checked(info);

        if (info.Status != SafeStatus.Error)
            (_safeBrokenAt, _toldBroken, _safeFailed) = (null, false, null);
        else if (!_toldBroken && Now - (_safeBrokenAt ??= Now) >= RepairTime)
            (_toldBroken, _safeFailed) = (true, new(info.Problem));

        if (Current switch
        {
            SafeProgramToast p => info.Status != SafeStatus.Open || info.Programs.Any(x => x.Exe.Equals(p.Exe, StringComparison.OrdinalIgnoreCase)),
            SafeFailedToast => info.Status != SafeStatus.Error,
            SafeLeftToast => info.Status == SafeStatus.Open,
            // Имена файлов закрытого сейфа на экране не оставляем.
            SafeCheckedToast { Files.Count: > 0 } when info.Status == SafeStatus.Closed => true,
            SafeCheckedToast t => t.Damaged > 0 && (info.Damaged == 0 || t.Files.Count == 0 && info.DamagedFiles.Count > 0),
            _ => false,
        })
            Hide();
        Decide();
    }

    private void Checked(SafeInfo info)
    {
        if (info.CheckedAt is not { } at)
            return;
        if (_checked is { Damaged: > 0 } && info.Damaged == 0)
            _checked = null;
        if (CheckTold != at)
        {
            CheckTold = at;
            CheckTelling?.Invoke(at);
            _checked = new(info.Damaged, [], info.CheckedAll);
            // Прошлый итог уже не нужен.
            if (Current is SafeCheckedToast)
                Hide();
        }

        if (info.DamagedFiles.Count > 0 && _listed != at)
        {
            _listed = at;
            _checked = new(info.Damaged, info.DamagedFiles, info.CheckedAll);
        }
    }

    private void Warn(SafeInfo info, DateTimeOffset now)
    {
        var soon = info is { Status: SafeStatus.Open, Until: { } until, Busy.Count: > 0 } && until - now <= SafeWarning ? new SafeSoonToast(until, info.Busy) : null;
        if (soon is null)
            _soon = null;
        if (Current is SafeSoonToast shown)
        {
            if (soon is null)
                Hide();
            else if (!shown.Busy.SequenceEqual(soon.Busy) || shown.Until != soon.Until)
            {
                Current = soon;
                Changed?.Invoke(ToastChange.Refreshed);
            }
        }
        else if (soon is not null && _warned != soon.Until)
        {
            // Один раз на каждый срок: крестик значит «знаю».
            (_warned, _soon) = (soon.Until, soon);
        }
    }

    public void SafeKnocked(SafeKnock knock)
    {
        // Одна и та же программа за одно открытие сейфа спрашивает один раз.
        if (knock.Exe is not { } exe || _safe?.Status != SafeStatus.Open || !_wanted.Add(exe))
            return;
        _wanting.Add(new(exe, knock.Publisher, knock.Problem));
        Decide();
    }

    private bool IsSafeWaiting => _soon is not null || _safeLeft is not null || _safeFailed is not null || _checked is not null || _wanting.Count > 0;

    private IEnumerable<Toast> SafeWaiting()
    {
        if (_safeFailed is { } failed)
            yield return failed;
        if (_checked is { } done)
            yield return done;
        if (_safeLeft is { } left)
            yield return left;
        foreach (var program in _wanting)
            yield return program;
    }

    private void TakeSafe(Toast toast)
    {
        switch (toast)
        {
            case SafeSoonToast:
                _soon = null;
                break;
            case SafeLeftToast:
                _safeLeft = null;
                break;
            case SafeFailedToast:
                _safeFailed = null;
                break;
            case SafeCheckedToast:
                _checked = null;
                break;
            case SafeProgramToast p:
                _wanting.Remove(p);
                break;
        }
    }

    private void PutBackSafe()
    {
        switch (Current)
        {
            case SafeSoonToast soon:
                _soon = soon;
                break;
            case SafeLeftToast left:
                _safeLeft = left;
                break;
            case SafeFailedToast failed:
                _safeFailed = failed;
                break;
            case SafeCheckedToast done:
                _checked ??= done;
                break;
            case SafeProgramToast p:
                _wanting.Insert(0, p);
                break;
        }
    }
}
