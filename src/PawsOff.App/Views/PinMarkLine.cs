using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using PawsOff.Core;

namespace PawsOff.App.Views;

/// <summary>Личная метка рядом с полем PIN. Пока связи со стражем нет, строки нет: PIN тогда всё равно не проверить.</summary>
public sealed class PinMarkLine : TextBlock
{
    private static int? _mark;
    private static event Action? Changed;

    /// <summary>Первое знакомство: объяснить, зачем она.</summary>
    public bool IsFirst
    {
        get;
        set
        {
            field = value;
            Fill();
        }
    }

    public PinMarkLine()
    {
        TextWrapping = TextWrapping.Wrap;
        FontSize = 13;
        LineHeight = 18;
        SetResourceReference(ForegroundProperty, "Look.Text2");
        Fill();
        Loaded += (_, _) =>
        {
            Changed += OnChanged;
            Fill();
        };
        Unloaded += (_, _) => Changed -= OnChanged;
        IsVisibleChanged += (_, _) => Fill();
    }

    /// <summary>Из любого потока.</summary>
    public static void Set(int? mark)
    {
        _mark = mark;
        Changed?.Invoke();
    }

    private void OnChanged() => Dispatcher.BeginInvoke(Fill);

    private void Fill()
    {
        // Пустая строка, а не Collapsed: скрытый элемент не узнал бы, что его страницу показали.
        Inlines.Clear();
        if (_mark is not { } mark)
            return;
        var parts = Loc.T(IsFirst ? "Pin_MarkFirst" : "Pin_Mark").Split("{0}");
        var words = new Run(PinMark.Text(mark, Loc.Culture.TwoLetterISOLanguageName == "ru")) { FontWeight = FontWeights.Medium };
        words.SetResourceReference(TextElement.ForegroundProperty, "Look.Text");
        Inlines.AddRange(new Inline[] { new Run(parts[0]), words, new Run(parts[1]) });
    }
}
