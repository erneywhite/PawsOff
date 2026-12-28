using System.ComponentModel;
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
        model.Quarantine.PickFolder = () =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { AddToRecent = false, Title = Loc.T("Quarantine_Pick") };
            return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
        };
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

    // ---- Мастер первого запуска ----

    /// <summary>Просят продолжить настройку.</summary>
    public event Action? SetupRequested;

    private bool _wizardOpen;

    public void OpenWizard(WizardViewModel model)
    {
        if (_wizardOpen)
            return;
        _wizardOpen = true;
        Wizard.Attach(model);
        Wizard.Visibility = Visibility.Visible;
        // Под мастером ничего нажать нельзя, в том числе с клавиатуры.
        Under.IsEnabled = false;
        if (IsLoaded)
        {
            Wizard.Enter();
            return;
        }

        void Start(object sender, RoutedEventArgs e)
        {
            Loaded -= Start;
            Wizard.Enter();
        }

        Loaded += Start;
    }

    /// <summary>Убрать мастер, не дойдя до конца.</summary>
    public void DropWizard()
    {
        if (!_wizardOpen)
            return;
        Under.IsEnabled = true;
        HeadButton.Focus();
        Wizard.Duck(HideWizard);
    }

    /// <summary>Настройка закончена: карточка тает, лапа улетает на вкладку «Охрана».</summary>
    public void FinishWizard(bool toPrograms)
    {
        if (!_wizardOpen)
            return;
        Under.IsEnabled = true;
        Tabs.SelectedIndex = toPrograms ? ProgramsPage : GuardTab;
        UpdateLayout();
        FlyHome();
        HeadButton.Focus();
        Wizard.Melt(HideWizard);
    }

    private void HideWizard()
    {
        _wizardOpen = false;
        Wizard.Visibility = Visibility.Collapsed;
        Wizard.Detach();
    }

    private void FlyHome()
    {
        if (!Motion.IsOn || !IsVisible || WindowState == WindowState.Minimized)
            return;
        var mark = (StateMark?)HeadButton.Template.FindName("Mark", HeadButton);
        var whole = new Rect(Flight.RenderSize is { Width: > 0 } size ? size : Under.RenderSize);
        var field = PawField.IsVisible && PawField.ActualHeight > 48
            ? PawField.TransformToVisual(Under).TransformBounds(new Rect(PawField.RenderSize)) : (Rect?)null;
        if (field is null && mark is null)
            return;

        // Большая лапа есть не всегда: когда программ много, ей нет места, и лететь остаётся в знак шапки.
        PawPose target;
        if (field is not null)
        {
            var at = BigPaw.TranslatePoint(default, Under);
            target = new(at.X, at.Y, BigPaw.Size, 0);
            BigPaw.Visibility = Visibility.Hidden;
        }
        else
        {
            var at = mark!.TranslatePoint(default, Under);
            target = new(at.X + 2.5, at.Y + 2.5, 27, 0);
            var bounce = new System.Windows.Media.ScaleTransform(1, 1);
            mark.RenderTransform = bounce;
            foreach (var property in new[] { System.Windows.Media.ScaleTransform.ScaleXProperty, System.Windows.Media.ScaleTransform.ScaleYProperty })
                Motion.Run(bounce, property, 500, (0, 0.5, null), (165, 1.18, Motion.Soft), (300, 1, Motion.Soft));
        }

        Flight.Visibility = Visibility.Visible;
        FlyingPaw.Put(Wizard.PawPlace);
        FlyingPaw.Tint(Wizard.PawTint);
        FlyingPaw.Recolor(((System.Windows.Media.SolidColorBrush)FindResource(field is null ? "Look.MarkText" : "Look.Paw")).Color, 200);
        var clip = new System.Windows.Media.RectangleGeometry(whole);
        Flight.Clip = clip;
        // Внизу лапу режет край таблицы, и к концу полёта она должна прийти уже подрезанной.
        if (field is { } edge)
            clip.BeginAnimation(System.Windows.Media.RectangleGeometry.RectProperty,
                new System.Windows.Media.Animation.RectAnimation(new Rect(0, 0, whole.Width, edge.Bottom), TimeSpan.FromMilliseconds(540)));
        FlyingPaw.FlyTo(target, 540, new(0.5, 0, 0.2, 1), () =>
        {
            BigPaw.Visibility = Visibility.Visible;
            Flight.Visibility = Visibility.Collapsed;
        });
    }

    private void OnResume(object sender, RoutedEventArgs e) => SetupRequested?.Invoke();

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
        if (_model.IsSetupPage)
        {
            SetupRequested?.Invoke();
            return;
        }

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

    private void OnSafeCreate(object sender, RoutedEventArgs e) => _model.Safe.Ask(SafeWish.Create);
    private void OnSafeOpen(object sender, RoutedEventArgs e) => _model.Safe.Ask(SafeWish.Open);
    private void OnSafeDamage(object sender, RoutedEventArgs e) => _model.Safe.Ask(SafeWish.Damage);
    private void OnSafeShow(object sender, RoutedEventArgs e) => _model.Safe.Ask(SafeWish.Show);
    private void OnSafeAdd(object sender, RoutedEventArgs e) => _model.Safe.Ask(SafeWish.AddProgram);
    private void OnSafeForget(object sender, RoutedEventArgs e) => _model.Safe.Ask(SafeWish.Forget);
    private void OnSafeMore(object sender, RoutedEventArgs e) => _model.Safe.Extend();
    private void OnSafeCheck(object sender, RoutedEventArgs e) => _model.Safe.Check();
    private void OnSafeClose(object sender, RoutedEventArgs e) => _model.Safe.Close();

    private void OnSafeForbid(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is SafeProgramRow row)
            _model.Safe.Forbid(row.Exe);
    }

    public void ShowGuard() => Tabs.SelectedIndex = GuardTab;

    public void ShowSettings() => Tabs.SelectedIndex = Tabs.Items.Count - 1;

    private void OnUpdate(object sender, RoutedEventArgs e) => _ = _model.Updates?.PressAsync();

    private void OnHealth(object sender, RoutedEventArgs e) => _ = _model.Health?.PressAsync();

    private void OnAbout(object sender, RoutedEventArgs e) => new AboutWindow { Owner = this }.ShowDialog();

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximize(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void OnPin(object sender, RoutedEventArgs e) =>
        _askPin?.Invoke(_model.HasPin ? PinWindow.Purpose.Change : PinWindow.Purpose.Create);

    private void OnHelloSettings(object sender, RoutedEventArgs e)
    {
        if (!Explorer.OpenAddress("ms-settings:signinoptions"))
            _model.Message = Loc.T("Settings_HelloOpenFailed");
    }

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

    private void OnReturn(object sender, RoutedEventArgs e) => _model.Quarantine.Return();
    private void OnDeleteForever(object sender, RoutedEventArgs e) => _ = _model.Quarantine.DeleteAsync();

    // Только показать файл в Проводнике: сама программа не запускается.
    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        if (_model.Selected is not { } row)
            return;
        _model.Message = Explorer.Select(row.Event.Process.ImagePath) ? "" : Loc.T("Journal_FolderFailed");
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
