using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using PawsOff.App.ViewModels;

namespace PawsOff.App.Views;

public partial class AlertWindow : Window
{
    private readonly AlertViewModel _model;
    private readonly Func<string?> _report;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private Guid? _shown;
    private bool _forced;

    public AlertWindow(AlertViewModel model, Func<string?> report)
    {
        _model = model;
        _report = report;
        InitializeComponent();
        // На маленьком экране прокручивается середина, кнопки остаются видны.
        // shortcut: берём основной монитор; на втором, поменьше, окно может не влезть.
        MaxHeight = SystemParameters.WorkArea.Height - 24;
        DataContext = model;
        _timer.Tick += (_, _) => OnTick();
        model.PropertyChanged += OnModelChanged;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        NativeWindow.RoundCorners(handle);
        if (!NativeWindow.HideFromCapture(handle))
            CaptureWarning.Visibility = Visibility.Visible;
        _timer.Start();
        ShowReleaseProgress();
    }

    // Пришли новые файлы, окно выросло вниз: кнопки не должны уйти за край экрана.
    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        var area = SystemParameters.WorkArea;
        if (area.Contains(new Point(Left, Top)) && Top + ActualHeight > area.Bottom - 12)
            Top = Math.Max(area.Top, area.Bottom - 12 - ActualHeight);
    }

    private void OnTick()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero)
            _model.SetObscured(NativeWindow.IsObscured(handle));
        ShowReleaseProgress();
    }

    // Долю считает модель, анимация только сглаживает шаги таймера.
    private void ShowReleaseProgress()
    {
        ReleaseButton.ApplyTemplate();
        if (ReleaseButton.Template.FindName("Fill", ReleaseButton) is not FrameworkElement fill)
            return;
        if (fill.Clip is not RectangleGeometry { IsFrozen: false } clip)
            fill.Clip = clip = new RectangleGeometry();
        var progress = _model.ReleaseProgress;
        var target = new Rect(0, 0, ReleaseButton.ActualWidth * progress, ReleaseButton.ActualHeight);
        if (progress == 0 || !SystemParameters.ClientAreaAnimation)
        {
            clip.BeginAnimation(RectangleGeometry.RectProperty, null);
            clip.Rect = target;
        }
        else
            clip.BeginAnimation(RectangleGeometry.RectProperty, new RectAnimation(target, _timer.Interval));
    }

    // Следующий алерт читают с начала.
    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_model.Current?.Id == _shown)
            return;
        _shown = _model.Current?.Id;
        Details.ScrollToTop();
    }

    // Enter и пробел не нажимают ничего: окно могло появиться, пока человек печатает или играет.
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space)
            e.Handled = true;
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (!e.IsRepeat)
                _ = _model.KeepFrozenAsync();
        }

        base.OnPreviewKeyDown(e);
    }

    protected override void OnPreviewKeyUp(KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space)
            e.Handled = true;
        base.OnPreviewKeyUp(e);
    }

    /// <summary>Выход из приложения или из Windows: решения не отправляем, процесс остаётся замороженным.</summary>
    public void ForceClose()
    {
        _forced = true;
        Close();
    }

    // Крестик значит то же, что Esc.
    protected override void OnClosing(CancelEventArgs e)
    {
        if (_model.HasAlert && !_forced && !Dispatcher.HasShutdownStarted)
        {
            e.Cancel = true;
            Dispatcher.BeginInvoke(() => _ = _model.KeepFrozenAsync());
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        _model.PropertyChanged -= OnModelChanged;
        _model.SetHover(false);
        _model.SetHint(null);
        base.OnClosed(e);
    }

    private void OnQuarantine(object sender, RoutedEventArgs e) => _ = _model.QuarantineAsync();
    private void OnRelease(object sender, RoutedEventArgs e) => _ = _model.ReleaseAsync();
    private void OnKeep(object sender, RoutedEventArgs e) => _ = _model.KeepFrozenAsync();
    private void OnReleaseEnter(object sender, MouseEventArgs e)
    {
        _model.SetHover(true);
        ShowReleaseProgress();
        OnHint(sender, e);
    }

    private void OnReleaseLeave(object sender, MouseEventArgs e)
    {
        _model.SetHover(false);
        ShowReleaseProgress();
        OnHintEnd(sender, e);
    }

    private void OnHint(object sender, MouseEventArgs e) => _model.SetHint((string)((FrameworkElement)sender).Tag);
    private void OnHintEnd(object sender, MouseEventArgs e) => _model.SetHint(null);
    private void OnDrag(object sender, MouseButtonEventArgs e) => DragMove();

    // Затухание внизу показывает, что ниже есть ещё строки.
    private void OnScroll(object sender, ScrollChangedEventArgs e) =>
        Fade.Visibility = Details.VerticalOffset < Details.ScrollableHeight - 1 ? Visibility.Visible : Visibility.Collapsed;

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        if (_report() is not { } report)
            return;
        try
        {
            Clipboard.SetText(report);
            _model.Message = Loc.T("Alert_Copied");
        }
        catch (ExternalException)
        {
            _model.Message = Loc.T("Alert_CopyFailed");
        }
    }
}
