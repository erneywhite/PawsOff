using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using PawsOff.App.ViewModels;

namespace PawsOff.App.Views;

/// <summary>Строка из кусков: обычных, приглушённых и выделенных меткой.</summary>
public sealed class PiecesBlock : TextBlock
{
    public static readonly DependencyProperty PiecesProperty = DependencyProperty.Register(
        nameof(Pieces), typeof(IReadOnlyList<Piece>), typeof(PiecesBlock),
        new PropertyMetadata(null, (o, _) => ((PiecesBlock)o).Fill()));

    public IReadOnlyList<Piece>? Pieces
    {
        get => (IReadOnlyList<Piece>?)GetValue(PiecesProperty);
        set => SetValue(PiecesProperty, value);
    }

    private void Fill()
    {
        Inlines.Clear();
        foreach (var piece in Pieces ?? [])
        {
            if (piece.Kind == PieceKind.Mark)
            {
                Inlines.Add(new InlineUIContainer(new MarkLabel(piece.Text)) { BaselineAlignment = BaselineAlignment.Baseline });
                continue;
            }

            var run = new Run(piece.Text);
            if (piece.Kind == PieceKind.Muted)
                run.SetResourceReference(TextElement.ForegroundProperty, "Look.Muted");
            Inlines.Add(run);
        }
    }

    private sealed class MarkLabel : Border
    {
        private readonly TextBlock _text;

        public MarkLabel(string text)
        {
            Child = _text = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis };
            _text.SetResourceReference(ForegroundProperty, "Look.MarkText");
            SetResourceReference(BackgroundProperty, "Look.Mark");
            CornerRadius = new CornerRadius(4);
            Padding = new Thickness(4, 0, 4, 0);
            Margin = new Thickness(-1, 0, -1, 0);
        }

        private static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty;

        // Без этого метка стоит на строке нижним краем и текст в ней выше соседнего.
        protected override Size MeasureOverride(Size constraint)
        {
            var size = base.MeasureOverride(constraint);
            TextBlock.SetBaselineOffset(this, _text.BaselineOffset);
            return size;
        }
    }
}
