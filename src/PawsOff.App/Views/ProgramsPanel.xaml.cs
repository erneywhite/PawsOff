using System.ComponentModel;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using PawsOff.App.ViewModels;

namespace PawsOff.App.Views;

/// <summary>Вкладка «Программы»: слева список, справа разбор одной программы или список отказов.</summary>
public partial class ProgramsPanel : UserControl
{
    // Лапа 200 px стоит на 52 px ниже края: столько её видно.
    private const double PawVisible = 148;

    private ProgramsViewModel? _model;
    private bool _syncing;
    private readonly DispatcherTimer _look = new() { Interval = TimeSpan.FromSeconds(2) };

    public ProgramsPanel()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Attach(DataContext as ProgramsViewModel);
        _look.Tick += async (_, _) => await LookAsync();
        IsVisibleChanged += async (_, _) =>
        {
            _look.IsEnabled = IsVisible;
            await LookAsync();
        };
        Split.SizeChanged += (_, e) => LeftColumn.Width = new GridLength(Math.Clamp(e.NewSize.Width * 0.26, 320, 440));
    }

    private void Attach(ProgramsViewModel? model)
    {
        if (_model is not null)
            _model.PropertyChanged -= OnModelChanged;
        _model = model;
        if (model is null)
            return;
        model.PropertyChanged += OnModelChanged;
        Sync();
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        Sync();
        // WPF помнит для экранного диктора старые строки отказов, и новую он не находит, хотя на экране она есть.
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
        {
            foreach (var part in new UIElement[] { this, RefusalsScroll, RefusalsList })
                UIElementAutomationPeer.FromElement(part)?.ResetChildrenCache();
            // Строка могла попасть в кэш до того, как в ней появилась кнопка.
            foreach (var row in UIElementAutomationPeer.FromElement(RefusalsList)?.GetChildren() ?? [])
                row.ResetChildrenCache();
        });
    }

    // Выбор в списке идёт за моделью: строки она заменяет целиком, и список сам его бы потерял.
    private void Sync()
    {
        if (_model is null)
            return;
        _syncing = true;
        var focused = List.IsKeyboardFocusWithin;
        var group = List.SelectedItem as GroupRow;
        if (!ReferenceEquals(List.ItemsSource, _model.Rows))
            List.GetBindingExpression(ItemsControl.ItemsSourceProperty)?.UpdateTarget();
        // Клавиатурой можно стоять и на заголовке группы, программа справа при этом та же.
        List.SelectedItem = focused && group is not null && _model.Rows.OfType<GroupRow>().FirstOrDefault(r => r.Key == group.Key) is { } same
            ? same : _model.SelectedRow;
        if (focused && List.SelectedItem is { } item)
        {
            List.UpdateLayout();
            (List.ItemContainerGenerator.ContainerFromItem(item) as ListBoxItem)?.Focus();
        }

        _syncing = false;
        FitPaw();
    }

    private void OnSelected(object sender, SelectionChangedEventArgs e)
    {
        // Это событие всплывает к вкладкам, а им оно чужое.
        e.Handled = true;
        if (!_syncing && List.SelectedItem is ItemRow row)
        {
            Details.ScrollToTop();
            _model?.Select(row.Id);
            _ = LookAsync();
        }
    }

    private void OnRowDown(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not GroupRow group)
            return;
        // Мышью заголовок только складывает группу, выбранной остаётся программа.
        e.Handled = true;
        _model?.Toggle(group.Key);
    }

    private void OnListKey(object sender, KeyEventArgs e)
    {
        if (List.SelectedItem is not GroupRow group)
            return;
        if (e.Key is Key.Enter or Key.Space || e.Key == Key.Left && group.IsOpen || e.Key == Key.Right && !group.IsOpen)
        {
            e.Handled = true;
            _model?.Toggle(group.Key);
        }
    }

    private void OnRefusals(object sender, RoutedEventArgs e) => _model?.ShowRefusals();
    private void OnNext(object sender, RoutedEventArgs e) => _model?.Next();
    private void OnEnterPin(object sender, RoutedEventArgs e) => _model?.AskSkip();

    private void OnClear(object sender, RoutedEventArgs e) => _model?.AskClear();

    private Task LookAsync() => IsVisible && _model is not null ? _model.LookAsync() : Task.CompletedTask;

    private async void OnRestart(object sender, RoutedEventArgs e)
    {
        if (_model is not null)
            await _model.RestartAsync();
    }

    private void OnTrust(object sender, RoutedEventArgs e) => _model?.AskTrust();

    private async void OnGuard(object sender, RoutedEventArgs e)
    {
        if (_model is { Page.Id: var id })
            await _model.GuardAsync(id);
    }

    private void OnSkip(object sender, RoutedEventArgs e)
    {
        if (_model is { Page.Id: var id })
            _model.Mark(id);
    }

    private async void OnGuardAgain(object sender, RoutedEventArgs e)
    {
        if (_model is not null && ((FrameworkElement)sender).DataContext is SkippedRow row)
            await _model.GuardAsync(row.Id);
    }

    private void OnDetailsChanged(object sender, ScrollChangedEventArgs e) => FitPaw();

    // Лапа живёт только в свободном месте, под текст не заезжает.
    private void FitPaw() => Paw.Visibility = _model is { IsProgram: true, Page.HasPaw: true } && Details.ViewportHeight > 0
        && Details.ExtentHeight <= Details.ViewportHeight - PawVisible ? Visibility.Visible : Visibility.Hidden;
}
