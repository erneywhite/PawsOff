using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace PawsOff.App.Views;

/// <summary>
/// Знак в шапке, вариант А из design/state-1.html: жёлтая заливка показывает, сколько закрыто, форма под
/// ней отличает выключенного сторожа (лапа без пальцев), пустой список и потерянную связь (пунктир).
/// </summary>
public sealed class StateMark : Grid
{
    private const double Side = 32, Paw = 27;

    public static readonly DependencyProperty StateProperty = DependencyProperty.Register(
        nameof(State), typeof(string), typeof(StateMark), new PropertyMetadata("", (o, _) => ((StateMark)o).Show()));

    private readonly Rectangle _frame = new() { RadiusX = 5, RadiusY = 5, StrokeThickness = 1.5 };
    private readonly PawScale _under = Centered();
    private readonly Grid _back = new();
    private readonly RectangleGeometry _fill = new(new Rect(0, 0, 0, Side));

    public string State { get => (string)GetValue(StateProperty); set => SetValue(StateProperty, value); }

    public StateMark()
    {
        Width = Height = Side;
        _back.Children.Add(_frame);
        _back.Children.Add(_under);
        var paw = Centered();
        paw.SetResourceReference(PawScale.DimProperty, "Look.MarkText");
        paw.SetResourceReference(PawScale.PalmFillProperty, "Look.MarkText");
        var front = new Border { CornerRadius = new CornerRadius(5), Child = paw, Clip = _fill };
        front.SetResourceReference(Border.BackgroundProperty, "Look.Mark");
        Children.Add(_back);
        Children.Add(front);
    }

    private static PawScale Centered() =>
        new() { Size = Paw, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

    private void Show()
    {
        var state = State;
        // Под целой заливкой рамку прячем, иначе красный виден на скруглениях. До конца движения она нужна.
        _back.Visibility = Visibility.Visible;
        if (state != "On")
        {
            var color = state is "Partial" or "Off" ? "Look.Refused" : "Look.Off";
            _frame.SetResourceReference(Shape.StrokeProperty, color);
            _frame.StrokeDashArray = state == "NoLink" ? [2, 1.5] : null;
            _under.SetResourceReference(PawScale.DimProperty, color);
            _under.SetResourceReference(PawScale.PalmFillProperty, color);
            _under.PalmOnly = state == "Off";
            _under.Outline = state == "NoLink" ? 0.9 : 0;
        }

        var target = new Rect(0, 0, state switch { "On" => Side, "Partial" => Side / 2, _ => 0 }, Side);
        if (!IsVisible || !SystemParameters.ClientAreaAnimation)
        {
            _fill.BeginAnimation(RectangleGeometry.RectProperty, null);
            _fill.Rect = target;
            HideBack();
            return;
        }

        var move = new RectAnimation(target, TimeSpan.FromMilliseconds(280)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        move.Completed += (_, _) => HideBack();
        _fill.BeginAnimation(RectangleGeometry.RectProperty, move);
    }

    private void HideBack() => _back.Visibility = State == "On" ? Visibility.Hidden : Visibility.Visible;
}
