using PawsOff.Core;

namespace PawsOff.App.ViewModels;

/// <summary>Очередь алертов и правила окна алерта. Окно только показывает то, что здесь.</summary>
public sealed class AlertViewModel : ViewModelBase
{
    /// <summary>Защита от двойного щелчка: вторая половина не должна решить судьбу следующего алерта.</summary>
    public static readonly TimeSpan SwitchGuard = TimeSpan.FromMilliseconds(500);

    private readonly Func<Guid, UserDecision, Task<GuardActionResult>> _decide;
    private readonly EventText _text;
    private readonly TimeProvider _time;
    private readonly ReleaseGate _gate;
    private readonly List<DenialEvent> _queue = [];
    private readonly HashSet<Guid> _reopened = [];
    private readonly HashSet<Guid> _dismissed = [];
    private long? _switchedAt;
    private bool _busy;
    private string _message = "";
    private string? _hintKey;

    public AlertViewModel(
        Func<Guid, UserDecision, Task<GuardActionResult>> decide, EventText text, TimeProvider? time = null)
    {
        _decide = decide;
        _text = text;
        _time = time ?? TimeProvider.System;
        _gate = new ReleaseGate(_time);
    }

    /// <summary>Очередь опустела или появился первый алерт: пора закрыть или открыть окно.</summary>
    public event Action? QueueChanged;

    public DenialEvent? Current => _queue.Count > 0 ? _queue[0] : null;
    public bool HasAlert => _queue.Count > 0;

    public TheftSigns Signs => Current is { } e ? TheftSignsReader.Read(e) : TheftSigns.None;

    /// <summary>«4 из 5», начиная с трёх признаков. Меньше трёх говорим словами.</summary>
    public string SignsNumber => TheftSignsReader.Count(Signs) is >= 3 and var n ? Loc.F("Alert_SignsNumber", n) + "  " : "";

    public string SignsText => SignsNumber.Length > 0 ? Loc.T("Alert_Signs") : EventText.SignWords(Signs);
    public string ClockText => Current is { } e ? "    " + EventText.Clock(e.Time) : "";
    public string FileTitle => Current is { } e ? EventText.TitleName(e.Process.ImagePath) : "";
    public string FileTip => Current is { } e ? e.Process.ImagePath : "";
    public string Target => Current is not { } e ? "" : e.AgainstGuard ? Loc.T("Alert_Target" + e.Reason) : Loc.F("Alert_Target", _text.Programs(e));
    // Подписанный интерпретатор остаётся на диске: им пользуется и сам человек.
    private string EndKey => Current is { } e && EventText.KeepsFile(e) ? "Alert_End" : "Alert_Quarantine";
    public string EndText => Loc.T(EndKey);
    public string EndHint => EndKey + "Note";

    public string State => Loc.T((Current?.ProcessGone == true ? "Alert_Gone" : "Alert_Explain") + (Current?.AgainstGuard == true ? "Guard" : ""));
    public IReadOnlyList<AlertRow> Rows => Current is { } e ? _text.AlertRows(e) : [];

    /// <summary>Подсказка под кнопками. Пояснение к кнопке важнее сообщения: по нему решают.</summary>
    public string Hint => _hintKey is { } key ? Loc.T(key) : Message.Length > 0 ? Message : Loc.T("Alert_Hint");

    public void SetHint(string? key)
    {
        _hintKey = key;
        Raise(nameof(Hint));
    }

    public string QueueText => _queue.Count > 1 ? Loc.F("Alert_Queue", _queue.Count - 1) : "";

    public string Message
    {
        get => _message;
        set
        {
            Set(ref _message, value);
            Raise(nameof(Hint));
        }
    }

    public bool IsReleaseEnabled => HasAlert && !_busy && _gate.IsOpen;

    public double ReleaseProgress => HasAlert ? _gate.Progress : 0;

    public string ReleaseText => _gate.SecondsLeft > 0
        ? Loc.F("Alert_ReleaseWait", _gate.SecondsLeft) : Loc.T("Alert_Release");

    /// <summary>Пришло новое или изменившееся событие.</summary>
    public void Update(DenialEvent e)
    {
        var index = _queue.FindIndex(x => x.Id == e.Id);
        if (!e.CanDecide || (e.Decision == UserDecision.KeepFrozen && !_reopened.Contains(e.Id)))
        {
            if (index >= 0)
                RemoveAt(index);
            return;
        }

        if (index >= 0)
        {
            _queue[index] = e;
            Raise();
        }
        else if (e.NeedsAlert && !_dismissed.Contains(e.Id))
        {
            _queue.Add(e);
            _gate.Reset();
            Raise();
            QueueChanged?.Invoke();
        }
    }

    /// <summary>Открыть решение по записи из журнала, в том числе уже «оставленной замороженной».</summary>
    public void Reopen(DenialEvent e)
    {
        if (!e.CanDecide)
            return;
        _reopened.Add(e.Id);
        _dismissed.Remove(e.Id);
        _queue.RemoveAll(x => x.Id == e.Id);
        _queue.Insert(0, e);
        _gate.Reset();
        Raise();
        QueueChanged?.Invoke();
    }

    /// <summary>Служба прислала всё заново: прежняя очередь больше не верна.</summary>
    public void Clear()
    {
        _queue.Clear();
        _reopened.Clear();
        _switchedAt = null;
        Message = "";
        Raise();
        QueueChanged?.Invoke();
    }

    public void SetHover(bool hovering)
    {
        _gate.SetHover(hovering);
        Tick();
    }

    public void SetObscured(bool obscured)
    {
        _gate.SetObscured(obscured);
        Tick();
    }

    public void Tick()
    {
        Raise(nameof(IsReleaseEnabled));
        Raise(nameof(ReleaseText));
    }

    public Task QuarantineAsync() =>
        _switchedAt is { } at && _time.GetElapsedTime(at) < SwitchGuard
            ? Task.CompletedTask
            : DecideAsync(UserDecision.Quarantine);

    public Task ReleaseAsync() =>
        IsReleaseEnabled ? DecideAsync(UserDecision.ReleaseWithoutAccess) : Task.CompletedTask;

    /// <summary>Esc и крестик. Окно уходит, даже если служба не ответила: процесс и так заморожен.</summary>
    public async Task KeepFrozenAsync()
    {
        if (Current is not { } e || _busy)
            return;
        _dismissed.Add(e.Id);
        _reopened.Remove(e.Id);
        RemoveAt(0);
        await _decide(e.Id, UserDecision.KeepFrozen);
    }

    private async Task DecideAsync(UserDecision decision)
    {
        if (Current is not { } e || _busy)
            return;
        _busy = true;
        Message = "";
        Tick();
        try
        {
            var result = await _decide(e.Id, decision);
            if (!result.Success)
            {
                Message = Loc.F("Alert_DecideFailed", result.Error);
                return;
            }

            var index = _queue.FindIndex(x => x.Id == e.Id);
            if (index >= 0)
                RemoveAt(index);
        }
        finally
        {
            _busy = false;
            Tick();
        }
    }

    private void RemoveAt(int index)
    {
        _queue.RemoveAt(index);
        if (index == 0)
        {
            _switchedAt = _time.GetTimestamp();
            _gate.Reset();
            _message = "";
        }

        Raise();
        QueueChanged?.Invoke();
    }
}
