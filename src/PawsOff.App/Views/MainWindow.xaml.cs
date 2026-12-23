using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using PawsOff.App.ViewModels;

namespace PawsOff.App.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _model;

    public MainWindow(MainViewModel model)
    {
        _model = model;
        InitializeComponent();
        DataContext = model;
    }

    // Крестик прячет окно в трей; выход через меню значка.
    protected override void OnClosing(CancelEventArgs e)
    {
        if (!Dispatcher.HasShutdownStarted)
        {
            e.Cancel = true;
            Hide();
        }

        base.OnClosing(e);
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        if (_model.SelectedReport is not { } report)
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
