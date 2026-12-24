using System.Windows;
using System.Windows.Controls;

namespace PawsOff.App.Views;

/// <summary>Карточка выбора. Сама не переключается: отметку ставит модель, когда служба согласилась или отказ отмечен.</summary>
public sealed class Option : RadioButton
{
    public static readonly DependencyProperty IsWaitingProperty = DependencyProperty.Register(nameof(IsWaiting), typeof(bool), typeof(Option));

    /// <summary>Выбор отмечен, но ещё не подтверждён.</summary>
    public bool IsWaiting { get => (bool)GetValue(IsWaitingProperty); set => SetValue(IsWaitingProperty, value); }

    protected override void OnToggle() { }
}
