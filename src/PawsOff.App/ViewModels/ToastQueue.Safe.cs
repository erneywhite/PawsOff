using PawsOff.Core;

namespace PawsOff.App.ViewModels;

/// <summary>Человек зашёл в закрытый сейф.</summary>
public sealed record SafeKnockToast : Toast;

/// <summary>В открытый сейф просится программа, которой человек его не разрешал.</summary>
public sealed record SafeProgramToast(string Exe, string? Publisher, string? Problem = null) : Toast;

/// <summary>Сейф вот-вот закроется, а в нём ещё пишут файлы.</summary>
public sealed record SafeSoonToast(DateTimeOffset Until, IReadOnlyList<SafeBusy> Busy) : Toast;

/// <summary>Сейф закрылся сам, пока в нём правили файлы.</summary>
public sealed record SafeLeftToast(IReadOnlyList<SafeBusy> Busy) : Toast;

public sealed record SafeFailedToast(string? Problem) : Toast;

public sealed partial class ToastQueue
{
    public static readonly TimeSpan SafeWarning = TimeSpan.FromMinutes(2);
    // Проводник перечитывает только что закрытую папку сам, и это не человек.
    private static readonly TimeSpan KnockQuiet = TimeSpan.FromSeconds(10), KnockAgain = TimeSpan.FromMinutes(1), KnockLives = TimeSpan.FromSeconds(30);

    private SafeInfo? _safe;
    private SafeKnockToast? _knock;
    private SafeSoonToast? _soon;
    private SafeLeftToast? _safeLeft;
    private SafeFailedToast? _safeFailed;
    private readonly List<SafeProgramToast> _wanting = [];
    private readonly HashSet<string> _wanted = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<SafeBusy> _written = [];
    private TimeSpan? _knockedAt, _safeClosedAt, _safeBrokenAt;
    private DateTimeOffset? _warned;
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

        if (IsShut(info) && before is not null && !IsShut(before))
            _safeClosedAt = Now;
        Warn(info, now);

        if (info.Status != SafeStatus.Error)
            (_safeBrokenAt, _toldBroken, _safeFailed) = (null, false, null);
        else if (!_toldBroken && Now - (_safeBrokenAt ??= Now) >= RepairTime)
            (_toldBroken, _safeFailed) = (true, new(info.Problem));

        if (!IsShut(info))
            _knock = null;
        if (Current switch
        {
            SafeKnockToast => !IsShut(info),
            SafeProgramToast p => info.Status != SafeStatus.Open || info.Programs.Any(x => x.Exe.Equals(p.Exe, StringComparison.OrdinalIgnoreCase)),
            SafeFailedToast => info.Status != SafeStatus.Error,
            SafeLeftToast => info.Status == SafeStatus.Open,
            _ => false,
        })
            Hide();
        Decide();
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
        if (knock.Exe is { } exe)
        {
            // Одна и та же программа за одно открытие сейфа спрашивает один раз.
            if (_safe?.Status != SafeStatus.Open || !_wanted.Add(exe))
                return;
            _wanting.Add(new(exe, knock.Publisher, knock.Problem));
        }
        else
        {
            if (_safe is null || !IsShut(_safe) || Now - _safeClosedAt < KnockQuiet || Now - _knockedAt < KnockAgain)
                return;
            _knockedAt = Now;
            _knock = new();
        }

        Decide();
    }

    // Закрывается: внутрь уже не пускает, и для человека это тот же закрытый сейф.
    private static bool IsShut(SafeInfo info) => info.Status is SafeStatus.Closed or SafeStatus.Closing;

    private void SafeTick()
    {
        if (_knock is not null && Now - _knockedAt > KnockLives)
            _knock = null;
    }

    private bool IsSafeWaiting => _knock is not null || _soon is not null || _safeLeft is not null || _safeFailed is not null || _wanting.Count > 0;

    private IEnumerable<Toast> SafeWaiting()
    {
        if (_safeFailed is { } failed)
            yield return failed;
        if (_knock is { } knock)
            yield return knock;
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
            case SafeKnockToast:
                _knock = null;
                break;
            case SafeLeftToast:
                _safeLeft = null;
                break;
            case SafeFailedToast:
                _safeFailed = null;
                break;
            case SafeProgramToast p:
                _wanting.Remove(p);
                break;
        }
    }

    // «Сейф закрыт» не возвращаем: через минуту это уже не ответ на щелчок.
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
            case SafeProgramToast p:
                _wanting.Insert(0, p);
                break;
        }
    }
}
