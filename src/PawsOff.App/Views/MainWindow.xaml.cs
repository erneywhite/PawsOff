using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using PawsOff.App.ViewModels;

namespace PawsOff.App.Views;

public partial class MainWindow : Window
{
    private const int GuardTab = 0, ProgramsPage = 1, JournalTab = 2;
    private readonly MainViewModel _model;
    private readonly Action<PinWindow.Purpose>? _askPin;
    private Guid? _shown;

    public MainWindow(MainViewModel model, Action<PinWindow.Purpose>? askPin = null)
    {
        _model = model;
        _askPin = askPin;
        InitializeComponent();
        DataContext = model;
        model.PropertyChanged += OnModelChanged;
        Frame.SizeChanged += (_, e) => model.Height = e.NewSize.Height;
        // На маленьком экране с крупным масштабом обычный размер вылез бы за край.
        var area = SystemParameters.WorkArea;
        Width = Math.Clamp(Width, MinWidth, Math.Max(MinWidth, area.Width));
        Height = Math.Clamp(Height, MinHeight, Math.Max(MinHeight, area.Height));
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        NativeWindow.RoundCorners(new WindowInteropHelper(this).Handle);
    }

    // Развёрнутое окно без рамки Windows выводит за край экрана на ширину невидимой рамки.
    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        Frame.Margin = new Thickness(WindowState == WindowState.Maximized ? 7 : 0);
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

    // Другую запись читают с начала, а обновление той же прокрутку не сбивает.
    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.Selected) || _model.Selected?.Event.Id == _shown)
            return;
        _shown = _model.Selected?.Event.Id;
        Details.ScrollToTop();
    }

    // Поиск идёт, только когда список видно: раз в минуту, не чаще.
    private void OnTab(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource == Tabs && Tabs.SelectedIndex == ProgramsPage)
            _model.Catalog.Refresh();
    }

    private void OnHead(object sender, RoutedEventArgs e)
    {
        switch (_model.State)
        {
            case "On" or "Off" or "NoLink":
                Tabs.SelectedIndex = GuardTab;
                break;
            case "Pending":
                if (_model.Journal.FirstOrDefault(r => r.Event.CanDecide) is { } row)
                    ShowInJournal(row);
                break;
            default:
                _model.Catalog.ShowTrouble();
                Tabs.SelectedIndex = ProgramsPage;
                break;
        }
    }

    private void OnUnmute(object sender, RoutedEventArgs e) => _model.Muted = [];

    /// <summary>Открыть журнал на записи, о которой говорило уведомление.</summary>
    public void ShowEvent(Guid id)
    {
        if (_model.Journal.FirstOrDefault(r => r.Event.Id == id) is { } row)
            ShowInJournal(row);
        else
            OnAllJournal(this, new RoutedEventArgs());
    }

    public void ShowSelf()
    {
        _model.JournalView = MainViewModel.SelfView;
        Tabs.SelectedIndex = JournalTab;
    }

    public void ShowProgram(string id)
    {
        if (_model.Programs.FirstOrDefault(p => p.Id == id) is { } row)
            _model.SelectedProgram = row;
        Tabs.SelectedIndex = GuardTab;
    }

    private void OnAbout(object sender, RoutedEventArgs e) => new AboutWindow { Owner = this }.ShowDialog();

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximize(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void OnPin(object sender, RoutedEventArgs e) =>
        _askPin?.Invoke(_model.HasPin ? PinWindow.Purpose.Change : PinWindow.Purpose.Create);

    private void OnRecoveryKey(object sender, RoutedEventArgs e) => _askPin?.Invoke(PinWindow.Purpose.NewKey);

    private void OnCopyCommand(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(EmergencyCommand.Text);
            _model.Message = Loc.T("Key_CommandCopied");
        }
        catch (ExternalException)
        {
            _model.Message = Loc.T("Alert_CopyFailed");
        }
    }

    private void OnAllJournal(object sender, RoutedEventArgs e)
    {
        _model.JournalView = MainViewModel.FilesView;
        Tabs.SelectedIndex = JournalTab;
    }

    private void OnRecent(object sender, SelectionChangedEventArgs e)
    {
        // Это событие всплывает к вкладкам, а им оно чужое.
        e.Handled = true;
        if (sender is not ListBox { SelectedItem: JournalRow row } list)
            return;
        list.SelectedItem = null;
        ShowInJournal(row);
    }

    private void ShowInJournal(JournalRow row)
    {
        _model.Selected = row;
        _model.JournalView = MainViewModel.FilesView;
        Tabs.SelectedIndex = JournalTab;
        JournalList.ScrollIntoView(row);
    }

    // Только показать файл в Проводнике: сама программа не запускается.
    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        if (_model.Selected is not { } row)
            return;
        try
        {
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            Process.Start(new ProcessStartInfo(explorer, $"/select,\"{row.Event.Process.ImagePath.Replace("\"", "")}\"") { UseShellExecute = false })?.Dispose();
            _model.Message = "";
        }
        catch (Win32Exception)
        {
            _model.Message = Loc.T("Journal_FolderFailed");
        }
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
