using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace PawsOff.App.Views;

/// <summary>Движение по кадрам, как в макетах.</summary>
internal static class Motion
{
    public static readonly KeySpline Soft = new(0.2, 0.8, 0.3, 1), Out = new(0, 0, 0.58, 1), In = new(0.42, 0, 1, 1), InOut = new(0.42, 0, 0.58, 1), Straight = new(0, 0, 1, 1);

    /// <summary>Анимации выключены в Windows: всё встаёт на место сразу.</summary>
    public static bool IsOn => SystemParameters.ClientAreaAnimation;

    /// <param name="delay">Мс до начала; всё это время держится первое значение, иначе вещь мелькнёт уже на месте.</param>
    public static void Run(IAnimatable target, DependencyProperty property, double delay, params (double At, double Value, KeySpline? Spline)[] frames) =>
        Run(target, property, delay, null, frames);

    public static void Run(IAnimatable target, DependencyProperty property, double delay, Action? done, params (double At, double Value, KeySpline? Spline)[] frames)
    {
        var move = new DoubleAnimationUsingKeyFrames();
        foreach (var (at, value, spline) in frames)
        {
            var time = TimeSpan.FromMilliseconds(delay + at);
            if (spline is null)
            {
                move.KeyFrames.Add(new DiscreteDoubleKeyFrame(value, TimeSpan.Zero));
                move.KeyFrames.Add(new DiscreteDoubleKeyFrame(value, time));
            }
            else
            {
                move.KeyFrames.Add(new SplineDoubleKeyFrame(value, time, spline));
            }
        }

        if (done is not null)
            move.Completed += (_, _) => done();
        target.BeginAnimation(property, move);
    }

    public static void Color(SolidColorBrush brush, double delay, params (double At, Color Value)[] frames)
    {
        var move = new ColorAnimationUsingKeyFrames();
        move.KeyFrames.Add(new DiscreteColorKeyFrame(frames[0].Value, TimeSpan.Zero));
        move.KeyFrames.Add(new DiscreteColorKeyFrame(frames[0].Value, TimeSpan.FromMilliseconds(delay)));
        foreach (var (at, value) in frames.Skip(1))
            move.KeyFrames.Add(new SplineColorKeyFrame(value, TimeSpan.FromMilliseconds(delay + at), Out));
        brush.BeginAnimation(SolidColorBrush.ColorProperty, move);
    }
}
