using System.Windows;
using System.Windows.Controls;

namespace PawsOff.App.Views;

/// <summary>Строка, в которой не хватает места: сжимается только середина имени, всё остальное видно целиком.</summary>
public sealed class ShrinkRow : Panel
{
    public static readonly DependencyProperty ShrinksProperty = DependencyProperty.RegisterAttached(
        "Shrinks", typeof(bool), typeof(ShrinkRow), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsParentMeasure));

    public static void SetShrinks(UIElement element, bool value) => element.SetValue(ShrinksProperty, value);
    public static bool GetShrinks(UIElement element) => (bool)element.GetValue(ShrinksProperty);

    protected override Size MeasureOverride(Size available)
    {
        var free = available.Width;
        foreach (UIElement child in Children)
        {
            if (GetShrinks(child))
                continue;
            child.Measure(new Size(Math.Max(0, free), available.Height));
            free -= child.DesiredSize.Width;
        }

        foreach (UIElement child in Children)
            if (GetShrinks(child))
                child.Measure(new Size(Math.Max(0, free), available.Height));
        var all = Children.Cast<UIElement>().ToArray();
        return new(Math.Min(available.Width, all.Sum(c => c.DesiredSize.Width)), all.Select(c => c.DesiredSize.Height).DefaultIfEmpty().Max());
    }

    protected override Size ArrangeOverride(Size size)
    {
        var x = 0.0;
        foreach (UIElement child in Children)
        {
            child.Arrange(new Rect(x, 0, child.DesiredSize.Width, size.Height));
            x += child.DesiredSize.Width;
        }

        return size;
    }
}
