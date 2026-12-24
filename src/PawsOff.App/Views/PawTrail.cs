using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PawsOff.App.Views;

/// <summary>Дорожка следов вместо полосы: пройденное зажигается по следу.</summary>
public sealed class PawTrail : Canvas
{
    private const double Side = 26, Step = 36, Shift = 18;

    public static readonly DependencyProperty CountProperty = DependencyProperty.Register(nameof(Count), typeof(int), typeof(PawTrail),
        new PropertyMetadata(0, (o, e) => ((PawTrail)o).Light((int)e.OldValue)));

    private readonly List<ScaleTransform> _sizes = [];

    public int Count { get => (int)GetValue(CountProperty); set => SetValue(CountProperty, value); }

    public PawTrail()
    {
        Height = Side + Shift;
        Width = Step * ViewModels.WizardViewModel.TrailLength;
        for (var i = 0; i < ViewModels.WizardViewModel.TrailLength; i++)
        {
            var size = new ScaleTransform(1, 1);
            var paw = new PawScale { Size = Side, RenderTransformOrigin = new(0.5, 0.5), RenderTransform = new TransformGroup { Children = { size, new RotateTransform(90) } } };
            SetLeft(paw, i * Step);
            SetTop(paw, i % 2 * Shift);
            _sizes.Add(size);
            Children.Add(paw);
        }

        Light(0);
    }

    private void Light(int was)
    {
        for (var i = 0; i < Children.Count; i++)
        {
            var paw = (PawScale)Children[i];
            foreach (var property in new[] { PawScale.DimProperty, PawScale.PalmFillProperty })
                paw.SetResourceReference(property, i < Count ? "Look.Paw" : "Look.Edge");
            if (i < was || i >= Count || !Motion.IsOn || !IsVisible)
                continue;
            foreach (var property in new[] { ScaleTransform.ScaleXProperty, ScaleTransform.ScaleYProperty })
                Motion.Run(_sizes[i], property, 0, (0, 1.5, null), (220, 1, Motion.Soft));
            Motion.Run(paw, OpacityProperty, 0, (0, 0, null), (220, 1, Motion.Soft));
        }
    }
}

/// <summary>Три точки: работа идёт.</summary>
public sealed class WaitDots : StackPanel
{
    public WaitDots()
    {
        Orientation = Orientation.Horizontal;
        VerticalAlignment = VerticalAlignment.Center;
        for (var i = 0; i < 3; i++)
        {
            var dot = new System.Windows.Shapes.Ellipse { Width = 5, Height = 5, Margin = new(i == 0 ? 0 : 3, 0, 0, 0) };
            dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "Look.Text2");
            Children.Add(dot);
        }

        IsVisibleChanged += (_, _) => Blink();
    }

    private void Blink()
    {
        for (var i = 0; i < Children.Count; i++)
        {
            if (!IsVisible || !Motion.IsOn)
            {
                Children[i].BeginAnimation(OpacityProperty, null);
                continue;
            }

            var blink = new System.Windows.Media.Animation.DoubleAnimationUsingKeyFrames
            {
                RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever, BeginTime = TimeSpan.FromMilliseconds(i * 140),
            };
            foreach (var (at, value) in new[] { (0, 0.3), (300, 1), (600, 0.3), (1000, 0.3) })
                blink.KeyFrames.Add(new System.Windows.Media.Animation.LinearDoubleKeyFrame(value, TimeSpan.FromMilliseconds(at)));
            Children[i].BeginAnimation(OpacityProperty, blink);
        }
    }
}
