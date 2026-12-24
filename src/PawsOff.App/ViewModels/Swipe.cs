namespace PawsOff.App.ViewModels;

/// <summary>Смахивание вправо: далеко или коротким рывком. Чистая арифметика, без окна.</summary>
public sealed class Swipe(double x, double y, TimeSpan time)
{
    public const double Far = 110, Flick = 0.6, Threshold = 6, FlickFrom = 16;
    private static readonly TimeSpan Window = TimeSpan.FromMilliseconds(90);
    private readonly Queue<(TimeSpan Time, double X)> _trail = new([(time, x)]);

    public bool IsActive { get; private set; }

    /// <summary>Сдвиг карточки. Влево она почти не идёт.</summary>
    public double Offset { get; private set; }

    /// <summary>Лапа чуть отстаёт от карточки.</summary>
    public static double Lag(double offset) => Math.Clamp(-offset * 0.09, -14, 4);
    public static double Fade(double offset) => offset > Far ? Math.Max(0.4, 1 - (offset - Far) / 300) : 1;

    public void Move(double toX, double toY, TimeSpan now)
    {
        var (dx, dy) = (toX - x, toY - y);
        if (!IsActive && (Math.Abs(dx) < Threshold || Math.Abs(dx) < Math.Abs(dy)))
            return;
        IsActive = true;
        _trail.Enqueue((now, toX));
        while (_trail.Count > 1 && now - _trail.Peek().Time > Window)
            _trail.Dequeue();
        Offset = dx > 0 ? dx : dx * 0.15;
    }

    /// <summary>Отпустили: убрать карточку или вернуть.</summary>
    public bool Release(double atX, TimeSpan now)
    {
        if (!IsActive)
            return false;
        while (_trail.Count > 1 && now - _trail.Peek().Time > Window)
            _trail.Dequeue();
        var (from, start) = _trail.Peek();
        var speed = now > from ? (atX - start) / (now - from).TotalMilliseconds : 0;
        return Offset > Far || Offset > FlickFrom && speed > Flick;
    }
}
