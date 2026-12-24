using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using PawsOff.App.ViewModels;

namespace PawsOff.App.Views;

/// <summary>Программа сменила папку с данными: новая уже закрыта, человек решает, так ли это.</summary>
public partial class MoveWindow : Window
{
    private readonly MoveViewModel _model;
    private bool _forced;

    public MoveWindow(MoveViewModel model)
    {
        InitializeComponent();
        DataContext = _model = model;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        NativeWindow.RoundCorners(handle);
        NativeWindow.HideFromCapture(handle);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _model.Later();
        }

        base.OnPreviewKeyDown(e);
    }

    /// <summary>Убрать окно, не отвечая за человека.</summary>
    public void ForceClose()
    {
        _forced = true;
        Close();
    }

    // Alt+F4 значит «решу потом». Посреди перезапуска программы закрывать нечего: её ещё надо запустить.
    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_forced && !Dispatcher.HasShutdownStarted)
        {
            e.Cancel = true;
            Dispatcher.BeginInvoke(_model.Later);
        }

        base.OnClosing(e);
    }

    private void OnMain(object sender, RoutedEventArgs e) => _ = _model.MainAsync();
    private void OnReady(object sender, RoutedEventArgs e) => _ = _model.KeepAsync();
    private void OnAgain(object sender, RoutedEventArgs e) => _ = _model.RestartAsync();
    private void OnSelf(object sender, RoutedEventArgs e) => _model.SelfClose();
    private void OnBack(object sender, RoutedEventArgs e) => _model.PutBack();
    private void OnLater(object sender, RoutedEventArgs e) => _model.Later();
    private void OnDrag(object sender, MouseButtonEventArgs e) => DragMove();
}
