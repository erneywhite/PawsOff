using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using PawsOff.Core;
using Path = System.Windows.Shapes.Path;

namespace PawsOff.App.Views;

/// <summary>Лапа-шкала: палец горит, если есть его признак кражи.</summary>
public sealed class PawScale : Canvas
{
    // Рисунок из design/final-5.html, поле 356×360 с началом в 45,38. Порядок пальцев как в TheftSigns.
    private static readonly (string Data, double X, double Y)[] Fingers =
    [
        ("M62 206 C73 205 80 222 94 229 C111 237 122 242 129 265 C135 287 123 299 106 294 C91 290 80 277 72 262 C63 247 51 236 51 220 C51 211 56 206 62 206 Z", -3, -13),
        ("M150 102 C165 101 161 125 169 143 C178 164 189 175 188 208 C187 229 181 239 171 239 C156 239 143 214 141 189 C140 172 141 163 137 144 C133 123 136 103 150 102 Z", -5, -10),
        ("M237 48 C249 48 250 65 252 83 C255 106 262 131 257 164 C253 193 247 214 232 214 C214 214 207 178 207 147 C207 127 211 117 217 95 C222 76 223 48 237 48 Z", 0, -5),
        ("M329 106 C340 106 341 119 337 134 C331 159 330 173 321 195 C313 215 301 240 288 240 C273 240 274 210 278 191 C285 161 298 146 313 121 C319 111 323 106 329 106 Z", 5, -9),
        ("M391 182 C406 183 398 202 391 217 C378 247 355 284 337 284 C323 284 323 261 331 246 C341 226 353 220 366 205 C375 195 382 182 391 182 Z", 4, -9),
    ];

    private const string Palm = "F0 M225 229 C253 229 273 243 289 262 C302 278 322 282 332 299 C349 328 330 367 302 384 C275 401 256 384 225 384 C194 384 175 401 149 384 C123 367 106 332 122 305 C131 290 143 290 155 271 C169 249 200 229 225 229 Z M214 315 L200.5 355 Q199.5 358 203 358 H247 Q250.5 358 249.5 355 L236 315 A27.5 27.5 0 1 0 214 315 Z";

    public static readonly DependencyProperty SignsProperty = Property<TheftSigns>(nameof(Signs));
    public static readonly DependencyProperty SizeProperty = Property<double>(nameof(Size));
    public static readonly DependencyProperty GlowProperty = Property<double>(nameof(Glow));
    public static readonly DependencyProperty LitProperty = Property<Brush>(nameof(Lit));
    public static readonly DependencyProperty DimProperty = Property<Brush>(nameof(Dim));
    public static readonly DependencyProperty PalmFillProperty = Property<Brush>(nameof(PalmFill));

    public static readonly DependencyProperty PalmOnlyProperty = Property<bool>(nameof(PalmOnly));
    public static readonly DependencyProperty OutlineProperty = Property<double>(nameof(Outline));

    /// <summary>Лапа без пальцев, ладонь крупнее и по центру.</summary>
    public bool PalmOnly { get => (bool)GetValue(PalmOnlyProperty); set => SetValue(PalmOnlyProperty, value); }

    /// <summary>Толщина контура; 0 рисует заливкой.</summary>
    public double Outline { get => (double)GetValue(OutlineProperty); set => SetValue(OutlineProperty, value); }

    public TheftSigns Signs { get => (TheftSigns)GetValue(SignsProperty); set => SetValue(SignsProperty, value); }
    public double Size { get => (double)GetValue(SizeProperty); set => SetValue(SizeProperty, value); }

    /// <summary>Радиус свечения горящих пальцев, 0 выключает.</summary>
    public double Glow { get => (double)GetValue(GlowProperty); set => SetValue(GlowProperty, value); }

    public Brush? Lit { get => (Brush?)GetValue(LitProperty); set => SetValue(LitProperty, value); }
    public Brush? Dim { get => (Brush?)GetValue(DimProperty); set => SetValue(DimProperty, value); }
    public Brush? PalmFill { get => (Brush?)GetValue(PalmFillProperty); set => SetValue(PalmFillProperty, value); }

    private static DependencyProperty Property<T>(string name) => DependencyProperty.Register(
        name, typeof(T), typeof(PawScale), new PropertyMetadata(default(T), (o, _) => ((PawScale)o).Draw()));

    /// <summary>Лапа целиком в исходных координатах рисунка, умноженных на масштаб.</summary>
    public static IReadOnlyList<Geometry> Whole(double scale, bool keyhole)
    {
        var parts = Parts(scale, keyhole);
        var fingers = new GeometryGroup { FillRule = FillRule.Nonzero };
        foreach (var finger in parts.SkipLast(1))
            fingers.Children.Add(finger);
        return [fingers, parts[^1]];
    }

    /// <summary>То же по частям: пять пальцев, потом ладонь.</summary>
    public static IReadOnlyList<Geometry> Parts(double scale, bool keyhole)
    {
        Geometry Part(string data, double x, double y)
        {
            var part = Geometry.Parse(data).Clone();
            part.Transform = new MatrixTransform(scale, 0, 0, scale, x * scale, y * scale);
            return part;
        }

        return [.. Fingers.Select(f => Part(f.Data, f.X, f.Y)), Part(keyhole ? Palm : Palm[..(Palm.IndexOf('Z') + 1)], 0, 0)];
    }

    private void Draw()
    {
        Children.Clear();
        Width = Height = Size;
        if (PalmOnly || Outline > 0)
        {
            var shape = new GeometryGroup { FillRule = FillRule.Nonzero };
            foreach (var (data, x, y) in PalmOnly ? [] : Fingers)
                shape.Children.Add(Shape(data, x, y));
            var palm = Shape(Palm, 0, 0);
            if (PalmOnly)
            {
                var s = Size / 360;
                palm.Transform = new TransformGroup { Children = { palm.Transform, new ScaleTransform(1.25, 1.25, 182 * s, 277 * s), new TranslateTransform(0, -97 * s) } };
            }

            foreach (var data in new[] { shape, palm })
                Children.Add(Outline > 0 ? new Path { Data = data, Stroke = PalmFill, StrokeThickness = Outline } : new Path { Data = data, Fill = PalmFill });
            return;
        }

        var lit = new GeometryGroup { FillRule = FillRule.Nonzero };
        var dim = new GeometryGroup { FillRule = FillRule.Nonzero };
        for (var i = 0; i < Fingers.Length; i++)
        {
            var (data, x, y) = Fingers[i];
            (((int)Signs & (1 << i)) != 0 ? lit : dim).Children.Add(Shape(data, x, y));
        }

        Children.Add(new Path { Data = dim, Fill = Dim });
        Children.Add(new Path { Data = Shape(Palm, 0, 0), Fill = PalmFill });
        // Одна тень на все горящие пальцы, иначе соседние наложатся друг на друга.
        Children.Add(new Path
        {
            Data = lit,
            Fill = Lit,
            Effect = Glow > 0 && PalmFill is SolidColorBrush glow
                ? new DropShadowEffect { Color = glow.Color, ShadowDepth = 0, Opacity = 1, BlurRadius = Glow } : null,
        });
    }

    private Geometry Shape(string data, double x, double y)
    {
        var scale = Size / 360;
        var geometry = Geometry.Parse(data).Clone();
        geometry.Transform = new MatrixTransform(scale, 0, 0, scale, (x - 45 + 2) * scale, (y - 38) * scale);
        return geometry;
    }
}
