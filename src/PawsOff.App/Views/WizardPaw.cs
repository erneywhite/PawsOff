using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace PawsOff.App.Views;

/// <summary>Где лапа стоит: левый верхний угол её квадрата, сторона и наклон.</summary>
public readonly record struct PawPose(double X, double Y, double Side, double Angle);

/// <summary>
/// Единственная лапа мастера. На приветствии она машет, по «Начать» перелетает на фон и там зажигается
/// по пальцу за шаг, а в конце улетает на вкладку «Охрана».
/// </summary>
public sealed class WizardPaw : Canvas
{
    private const double Field = 360, FlyTime = 640;
    private static readonly KeySpline Fly = new(0.3, 0, 0.15, 1);

    private readonly SolidColorBrush[] _fills;
    private readonly ScaleTransform[] _sizes;
    private readonly TranslateTransform[] _taps;
    private readonly ScaleTransform _scale = new(1, 1);
    private readonly RotateTransform _angle = new(0, Field * 0.5, Field * 0.9);
    private readonly TranslateTransform _place = new(), _peek = new();

    public WizardPaw()
    {
        IsHitTestVisible = false;
        Width = Height = Field;
        var parts = PawScale.Parts(1, keyhole: true);
        _fills = [.. parts.Select(_ => new SolidColorBrush(PawColor))];
        _sizes = [.. parts.Select(p => new ScaleTransform(1, 1, p.Bounds.X + p.Bounds.Width / 2, p.Bounds.Bottom))];
        _taps = [.. parts.Select(_ => new TranslateTransform())];
        for (var i = 0; i < parts.Count; i++)
        {
            Children.Add(new System.Windows.Shapes.Path
            {
                Data = parts[i],
                Fill = _fills[i],
                // Рисунок начинается в точке 43,38.
                RenderTransform = new TransformGroup { Children = { _sizes[i], _taps[i], new TranslateTransform(-43, -38) } },
            });
        }

        RenderTransform = new TransformGroup { Children = { _angle, _scale, _place, _peek } };
    }

    /// <summary>Налить часть до уровня от 0 до 1: снизу жёлтое, сверху ещё нет.</summary>
    public void Pour(int part, double level)
    {
        var path = (System.Windows.Shapes.Path)Children[part];
        path.StrokeThickness = 0;
        var (full, empty) = (PawColor, ((SolidColorBrush)FindResource("Look.Unlit")).Color);
        path.Fill = level <= 0 ? new SolidColorBrush(empty) : level >= 1 ? new SolidColorBrush(full) : new LinearGradientBrush(
            [new(empty, 0), new(empty, 1 - level), new(full, 1 - level), new(full, 1)], new Point(0, 0), new Point(0, 1));
    }

    /// <summary>Часть долилась: коротко подпрыгивает.</summary>
    public void Pop(int part)
    {
        foreach (var property in new[] { ScaleTransform.ScaleXProperty, ScaleTransform.ScaleYProperty })
            Motion.Run(_sizes[part], property, 0, (0, 1, null), (110, 1.06, Motion.Soft), (300, 1, Motion.Soft));
    }

    /// <summary>Шаг, на котором всё встало: вместо части один пунктир.</summary>
    public void Miss(int part)
    {
        var path = (System.Windows.Shapes.Path)Children[part];
        path.Fill = null;
        path.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "Look.Text");
        path.StrokeThickness = 3;
        path.StrokeDashArray = [3, 2.5];
    }

    public static Color PawColor => Color.FromRgb(0xFF, 0xC3, 0x1A);

    public PawPose Pose { get; private set; }

    private Color Named(string name) => (Color)FindResource("Look.Wizard" + name);

    /// <summary>Поставить без движения. Если лапа машет, пусть домашет: окно могли потянуть за край как раз сейчас.</summary>
    public void Put(PawPose pose)
    {
        Pose = pose;
        foreach (var (target, property) in Moving)
            target.BeginAnimation(property, null);
        (_place.X, _place.Y, _angle.Angle) = (pose.X, pose.Y, pose.Angle);
        _scale.ScaleX = _scale.ScaleY = pose.Side / Field;
    }

    /// <summary>Бросить махать и прятаться.</summary>
    public void Rest()
    {
        _angle.BeginAnimation(RotateTransform.AngleProperty, null);
        _peek.BeginAnimation(TranslateTransform.YProperty, null);
    }

    private (IAnimatable, DependencyProperty)[] Moving =>
    [
        (_place, TranslateTransform.XProperty), (_place, TranslateTransform.YProperty),
        (_scale, ScaleTransform.ScaleXProperty), (_scale, ScaleTransform.ScaleYProperty),
    ];

    public void FlyTo(PawPose pose, double time = FlyTime, KeySpline? spline = null, Action? done = null)
    {
        spline ??= Fly;
        Pose = pose;
        void Move(IAnimatable target, DependencyProperty property, double from, double to, Action? last = null) =>
            Motion.Run(target, property, 0, last, (0, from, null), (time, to, spline));

        Motion.Run(_peek, TranslateTransform.YProperty, 0, (0, _peek.Y, null), (time, 0, spline));
        Move(_angle, RotateTransform.AngleProperty, _angle.Angle, pose.Angle);
        Move(_scale, ScaleTransform.ScaleXProperty, _scale.ScaleX, pose.Side / Field);
        Move(_scale, ScaleTransform.ScaleYProperty, _scale.ScaleY, pose.Side / Field);
        Move(_place, TranslateTransform.XProperty, _place.X, pose.X);
        Move(_place, TranslateTransform.YProperty, _place.Y, pose.Y, done);
    }

    /// <summary>Выглянуть снизу и помахать.</summary>
    public void Peek()
    {
        Motion.Run(_peek, TranslateTransform.YProperty, 120, (0, 330, null), (380, 0, Motion.Soft));
        Motion.Run(_angle, RotateTransform.AngleProperty, 400, (0, 0, null), (165, -18, Motion.InOut), (330, 10, Motion.InOut),
            (495, -18, Motion.InOut), (630, -5, Motion.InOut), (750, Pose.Angle, Motion.InOut));
    }

    /// <summary>Спрятаться вниз.</summary>
    public void Duck(double way) => Motion.Run(_peek, TranslateTransform.YProperty, 0, (0, _peek.Y, null), (240, way, Motion.In));

    /// <summary>Перекрасить без движения.</summary>
    /// <param name="lit">Сколько частей горит: пять пальцев и ладонь. Ноль для приветствия: лапа яркая вся.</param>
    /// <param name="full">Охрана включена везде.</param>
    public void Paint(int lit, bool full)
    {
        for (var i = 0; i < _fills.Length; i++)
        {
            _fills[i].BeginAnimation(SolidColorBrush.ColorProperty, null);
            _fills[i].Color = Target(i, lit, full);
        }
    }

    private Color Target(int part, int lit, bool full) => lit == 0 ? PawColor : Named(part >= lit ? "Off" : full ? "Full" : "On");

    /// <param name="flying">Лапа ещё летит: палец вспыхивает по дороге, без своего движения.</param>
    public void Light(int was, int lit, bool full, bool flying = false)
    {
        for (var i = 0; i < _fills.Length; i++)
        {
            var (from, to) = (_fills[i].Color, Target(i, lit, full));
            if (flying)
            {
                if (lit > 0 && i == lit - 1)
                    Motion.Color(_fills[i], 0, (0, from), (FlyTime * 0.7, Named("Hot")), (FlyTime, to));
                else
                    Motion.Color(_fills[i], 0, (0, from), (FlyTime, to));
            }
            else if (i >= was && i < lit)
            {
                Motion.Color(_fills[i], 120, (0, from), (275, Named("Hot")), (500, to));
                foreach (var property in new[] { ScaleTransform.ScaleXProperty, ScaleTransform.ScaleYProperty })
                    Motion.Run(_sizes[i], property, 120, (0, 0.86, null), (275, 1.06, Motion.Soft), (500, 1, Motion.Soft));
            }
            else if (from != to)
            {
                Motion.Color(_fills[i], full ? 470 : 0, (0, from), (full ? 300 : 240, to));
            }
        }
    }

    /// <summary>Пальцы барабанят, пока идёт поиск.</summary>
    public void Drum(bool on)
    {
        for (var i = 0; i < _taps.Length - 1; i++)
        {
            if (!on)
            {
                _taps[i].BeginAnimation(TranslateTransform.YProperty, null);
                continue;
            }

            var tap = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever, BeginTime = TimeSpan.FromMilliseconds(i * 110) };
            foreach (var (at, value) in new[] { (0, 0.0), (420, 9.0), (840, 0.0), (1400, 0.0) })
                tap.KeyFrames.Add(new SplineDoubleKeyFrame(value, TimeSpan.FromMilliseconds(at), Motion.InOut));
            _taps[i].BeginAnimation(TranslateTransform.YProperty, tap);
        }
    }

    public void Tint(Color color)
    {
        foreach (var fill in _fills)
        {
            fill.BeginAnimation(SolidColorBrush.ColorProperty, null);
            fill.Color = color;
        }
    }

    /// <summary>Цвет всей лапы, когда она улетает на своё место в главном окне.</summary>
    public void Recolor(Color to, double time)
    {
        foreach (var fill in _fills)
            Motion.Color(fill, 0, (0, fill.Color), (time, to));
    }
}
