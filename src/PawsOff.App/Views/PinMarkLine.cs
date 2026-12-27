using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Threading;
using PawsOff.Core;

namespace PawsOff.App.Views;

/// <summary>
/// Личная метка рядом с полем PIN. Видна, только пока окно принимает ввод: чужое окно с вырезом поверх нашего показало бы настоящую
/// метку, а PIN забрало бы себе. Пока связи со стражем нет, строки нет: PIN тогда всё равно не проверить.
/// </summary>
public sealed class PinMarkLine : TextBlock
{
    private static int? _mark;
    // Не Window.IsActive: окно, открытое в фоне, WPF считает активным, хотя ввод идёт другому.
    private readonly DispatcherTimer _front = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(100) };
    private bool _shown;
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
        _front.Tick += (_, _) =>
        {
            if (_shown != CanShow)
                Fill();
        };
        Loaded += (_, _) =>
        {
            Changed += OnChanged;
            _front.Start();
            Fill();
        };
        Unloaded += (_, _) =>
        {
            Changed -= OnChanged;
            _front.Stop();
        };
        IsVisibleChanged += (_, _) => Fill();
    }

    /// <summary>Из любого потока.</summary>
    public static void Set(int? mark)
    {
        _mark = mark;
        Changed?.Invoke();
    }

    private bool CanShow => IsFirst || PresentationSource.FromVisual(this) is not HwndSource source || NativeWindow.IsInFront(source.Handle);

    private void OnChanged() => Dispatcher.BeginInvoke(Fill);

    private void Fill()
    {
        // Пустая строка, а не Collapsed: скрытый элемент не узнал бы, что его страницу показали.
        Inlines.Clear();
        if (_mark is not { } mark)
            return;
        _shown = CanShow;
        if (!_shown)
        {
            Inlines.Add(new Run(Loc.T("Pin_MarkHidden")));
            return;
        }

        var parts = Loc.T(IsFirst ? "Pin_MarkFirst" : "Pin_Mark").Split("{0}");
        var words = new Run(PinMark.Text(mark, Loc.Culture.TwoLetterISOLanguageName == "ru")) { FontWeight = FontWeights.Medium };
        words.SetResourceReference(TextElement.ForegroundProperty, "Look.Text");
        Inlines.AddRange(new Inline[] { new Run(parts[0]), words, new Run(parts[1]) });
    }
}
