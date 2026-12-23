namespace PawsOff.App.ViewModels;

/// <summary>
/// Когда активна кнопка «Отпустить без доступа»: окно 3 секунды на виду и мышь секунду на кнопке.
/// Перекрытие окна и новый алерт начинают отсчёт заново.
/// </summary>
public sealed class ReleaseGate
{
    public static readonly TimeSpan ShowDelay = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan HoverDelay = TimeSpan.FromSeconds(1);

    private readonly TimeProvider _time;
    private long _shownAt;
    private long? _hoverAt;
    private bool _obscured;

    public ReleaseGate(TimeProvider time)
    {
        _time = time;
        Reset();
    }

    public void Reset()
    {
        _shownAt = _time.GetTimestamp();
        if (_hoverAt is not null)
            _hoverAt = _shownAt;
    }

    public void SetHover(bool hovering)
    {
        if (!hovering)
            _hoverAt = null;
        else
            _hoverAt ??= _time.GetTimestamp();
    }

    public void SetObscured(bool obscured)
    {
        if (_obscured && !obscured)
            Reset();
        _obscured = obscured;
    }

    public bool IsOpen =>
        !_obscured
        && _time.GetElapsedTime(_shownAt) >= ShowDelay
        && _hoverAt is { } hover
        && _time.GetElapsedTime(hover) >= HoverDelay;

    /// <summary>Заливка кнопки, пока на ней держат мышь: 0 в начале, 1 когда кнопка включится.</summary>
    public double Progress
    {
        get
        {
            if (_obscured || _hoverAt is not { } hover)
                return 0;
            var held = _time.GetElapsedTime(hover);
            var beforeHover = _time.GetElapsedTime(_shownAt, hover);
            var needed = ShowDelay - beforeHover > HoverDelay ? ShowDelay - beforeHover : HoverDelay;
            return Math.Clamp(held / needed, 0, 1);
        }
    }

    /// <summary>Сколько целых секунд осталось от первых трёх, для подписи кнопки.</summary>
    public int SecondsLeft => Math.Max(0, (int)Math.Ceiling((ShowDelay - _time.GetElapsedTime(_shownAt)).TotalSeconds));
}
