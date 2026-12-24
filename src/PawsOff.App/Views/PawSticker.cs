using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace PawsOff.App.Views;

/// <summary>Лапа-наклейка из design/toast-3.html: тёмная, с толстым жёлтым кантом, видна на любом фоне.</summary>
public sealed class PawSticker : Canvas
{
    private const double Side = 92, Edge = 52;

    public PawSticker()
    {
        Width = Height = Side;
        foreach (var isEdge in new[] { true, false })
        {
            // Поле рисунка 450 на 450, кант выходит за лапу на половину своей толщины.
            foreach (var shape in PawScale.Whole(Side / 450, keyhole: !isEdge))
            {
                var path = new System.Windows.Shapes.Path { Data = shape };
                path.SetResourceReference(Shape.FillProperty, isEdge ? "Look.Mark" : "Look.MarkText");
                if (isEdge)
                {
                    path.SetResourceReference(Shape.StrokeProperty, "Look.Mark");
                    path.StrokeThickness = Edge * Side / 450;
                    path.StrokeLineJoin = PenLineJoin.Round;
                }

                Children.Add(path);
            }
        }
    }
}
