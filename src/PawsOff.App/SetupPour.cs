using PawsOff.Setup;

namespace PawsOff.App;

/// <summary>
/// Сколько жёлтого в каждой части лапы. Установка докладывает рывками, а о ходе WinFsp не говорит вовсе, поэтому
/// внутри шага уровень ползёт сам и ждёт у края. Часть полна только тогда, когда её шаг и правда кончился.
/// </summary>
public sealed class SetupPour
{
    public const int Parts = 6;
    private const double FillMs = 300, Edge = 0.9;

    private readonly double[] _levels = new double[Parts];
    private double _share, _spent;
    private int _step;
    private bool _done;

    /// <summary>Какой шаг видно сейчас. Быстрые шаги показ догоняет, а не проскакивает.</summary>
    public int Shown { get; private set; }

    /// <summary>Лапа полна.</summary>
    public bool IsFull => Shown == Parts;

    public double Level(SetupPart part) => _levels[(int)part];

    public void Report(SetupPart part, double share)
    {
        if ((int)part != _step)
            _share = 0;
        (_step, _share) = ((int)part, Math.Max(share, (int)part == _step ? _share : 0));
    }

    public void Finish() => _done = true;

    public void Tick(double milliseconds)
    {
        if (IsFull)
            return;
        _spent += milliseconds;
        var over = _done || _step > Shown || _share >= 1;
        var usual = Shown == (int)SetupPart.Driver ? 6000 : 2000;
        var goal = over ? 1 : Edge * Math.Max(_step == Shown ? _share : 0, 1 - Math.Exp(-_spent / usual));
        _levels[Shown] = Math.Min(goal, _levels[Shown] + milliseconds / FillMs);
        // На полном шаге ждём следующего: последний кончается только вместе с установкой.
        if (_levels[Shown] >= 1 && (_done || _step > Shown))
            (Shown, _spent) = (Shown + 1, 0);
    }
}
