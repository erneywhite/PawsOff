using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using PawsOff.App.ViewModels;

namespace PawsOff.App.Views;

/// <summary>Мастер первого запуска поверх главного окна. Раскладка и движение из design/programs-4.html.</summary>
public partial class WizardPanel : UserControl
{
    private const double FootHeight = 65;
    private readonly bool _still;
    private WizardViewModel? _model;
    private int _lit;
    private bool _stamped, _scrolled, _drums, _leaving;

    public static ProgramIcon KeyIcon { get; } = new(null, true);

    /// <summary>Где в главном окне место для лапы; null, если большой лапы сейчас не видно.</summary>
    public Func<Rect?>? Home { get; set; }

    public WizardPanel() : this(!Motion.IsOn)
    {
    }

    /// <param name="still">Без движения: для снимков в тестах и когда анимации выключены в Windows.</param>
    public WizardPanel(bool still)
    {
        _still = still;
        InitializeComponent();
        PinField.TypeOnly(Pin, Again);
        Ticks.ItemsSource = new[] { "Wiz_TickPin", "Wiz_TickKey", "Wiz_TickStart" }.Select(Loc.T).ToArray();
        Veil.SizeChanged += (_, e) => Fit(e.NewSize);
    }

    private IEnumerable<(FrameworkElement Page, WizardStep[] Steps, FrameworkElement Rows)> AllPages =>
    [
        (HelloPage, [WizardStep.Hello], HelloRows), (ConsentPage, [WizardStep.Consent], ConsentRows), (SearchPage, [WizardStep.Search, WizardStep.Found], DriveRows),
        (ChoosePage, [WizardStep.Choose], ChooseRows), (CopiesPage, [WizardStep.Copies], CopiesRows), (PinPage, [WizardStep.Pin], PinRows),
        (KeyPage, [WizardStep.Key], KeyRows), (CheckPage, [WizardStep.Check], CheckRows), (GuardPage, [WizardStep.Guard], GuardRows),
    ];

    public void Attach(WizardViewModel model)
    {
        _model = model;
        DataContext = model;
        _leaving = false;
        Paw.Rest();
        model.PropertyChanged += OnChanged;
        model.Moved += OnMoved;
        Sync();
        Place();
        Paw.Paint(_lit = model.Number is 0 ? 0 : Math.Min(model.Number, 6), model.IsAllGuarded);
        _stamped = model.HasStamp;
    }

    public void Detach()
    {
        if (_model is null)
            return;
        _model.PropertyChanged -= OnChanged;
        _model.Moved -= OnMoved;
        _model = null;
        DataContext = null;
        Pin.Clear();
        Again.Clear();
        Key.Clear();
        Hide(secret: false);
    }

    // ---- Раскладка ----

    private void Fit(Size size)
    {
        Card.Width = Math.Max(0, Math.Min(880, size.Width - 24));
        Card.Height = Math.Max(0, Math.Min(600, size.Height - 16));
        Place();
    }

    private PawPose HelloPose => new(Card.Width - 2 - 48 - 300, Card.Height - 2 - 38 - 300, 300, -10);

    private PawPose BackPose
    {
        get
        {
            var side = Math.Max(0, Card.Height - 2 - 60 - FootHeight - 11);
            return new(Card.Width - 2 - 24 - side, 60, side, 0);
        }
    }

    private void Place()
    {
        if (_model is not null && !double.IsNaN(Card.Width))
            Paw.Put(_model.Step == WizardStep.Hello ? HelloPose : BackPose);
    }

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private void Sync()
    {
        if (_model is not { } m)
            return;
        foreach (var (page, steps, _) in AllPages)
            page.Visibility = Show(steps.Contains(m.Step));
        Top.Visibility = Show(m.Step != WizardStep.Hello);
        FoundLine.Visibility = Show(m.Step == WizardStep.Found);
        LookingLine.Visibility = Show(m.Step == WizardStep.Search);
        HelloSaid.Visibility = Show(m.HelloText.Length > 0);
        Refused.Visibility = Show(m.RefusedText.Length > 0);
        Undecided.Visibility = Show(m.UndecidedText.Length > 0);
        Stamp.Visibility = Show(m.HasStamp);
        StampWaits.Visibility = Show(m.HasStampWaits);
        StampPaw.Size = m.HasStampWaits ? 52 : 84;
        BackButton.Visibility = Show(m.CanBack);
        Next.Visibility = Show(m.HasNext);
        LaterButton.Visibility = Show(m.IsAsking && !m.IsQuitting);
        SelfButton.Visibility = Show(m.CanSelfClose && m.CanRestart);
        RestartButton.Visibility = Show(m.CanRestart);
        CloseButton.Visibility = StayButton.Visibility = Show(m.IsQuitting);
        FootNote.SetResourceReference(TextBlock.ForegroundProperty, m.IsQuitting ? "Look.Text" : "Look.Text2");
        Next.IsDefault = m.HasNext;
        RestartButton.IsDefault = m.CanRestart;
        StayButton.IsDefault = m.IsQuitting;
        Told.Text = m.Told;
        Hide(m.HasSecret);
        if (m.IsSearching != _drums && !_still)
            Paw.Drum(_drums = m.IsSearching);
    }

    // Ключ и PIN не должны попасть в чужую запись экрана.
    private void Hide(bool secret)
    {
        if (Window.GetWindow(this) is not { } window || new WindowInteropHelper(window).Handle is var handle && handle == IntPtr.Zero)
            return;
        _ = secret ? NativeWindow.HideFromCapture(handle) : NativeWindow.ShowToCapture(handle);
    }

    // ---- Движение ----

    private void OnChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Поиск сообщает о себе по имени десять раз в секунду, и вид страницы от этого не меняется.
        if (_model is not { } m || e.PropertyName is { Length: > 0 })
            return;
        Sync();
        if (m.Step == WizardStep.Guard)
        {
            Follow();
            if (m.HasStamp && !_stamped)
                Strike();
            _stamped = m.HasStamp;
            Light(6, false);
        }

        if (m.Problem.Length > 0)
            FocusField();
        else
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, KeepFocus);
    }

    private void OnMoved(bool forward)
    {
        if (_model is not { } m)
            return;
        // Поиск закончился на том же экране: ехать нечему.
        var same = m.Step == WizardStep.Found && forward;
        var flies = forward ? m.Step == WizardStep.Consent : m.Step == WizardStep.Hello;
        Pin.Clear();
        Again.Clear();
        Key.Clear();
        if (m.Step == WizardStep.Guard)
            (_stamped, _scrolled) = (false, false);
        if (_still)
            Place();
        else if (flies)
            Paw.FlyTo(m.Step == WizardStep.Hello ? HelloPose : BackPose);
        Light(Math.Min(m.Number, 6), flies);
        if (!same && !_still)
            SlideIn(forward ? 28 : -28, flies ? 200 : 0);
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, FocusNext);
    }

    private void Light(int lit, bool flying)
    {
        var full = _model!.IsAllGuarded;
        if (_still)
            Paw.Paint(lit, full);
        else
            Paw.Light(_lit, lit, full, flying);
        _lit = lit;
    }

    private void SlideIn(double from, double delay)
    {
        foreach (UIElement line in TopText.Children)
            Come(line, TranslateTransform.XProperty, from, 240, delay);
        var rows = AllPages.First(p => p.Page.Visibility == Visibility.Visible).Rows;
        rows.UpdateLayout();
        Rise(rows, _model!.Step == WizardStep.Hello ? 90 : 45, delay + 60);
    }

    private static void Rise(FrameworkElement rows, double step, double delay)
    {
        IEnumerable<UIElement> lines = rows is Panel panel ? panel.Children.Cast<UIElement>()
            : Enumerable.Range(0, Math.Min(12, ((ItemsControl)rows).Items.Count)).Select(i => ((ItemsControl)rows).ItemContainerGenerator.ContainerFromIndex(i)).OfType<UIElement>();
        foreach (var (line, i) in lines.Select((l, i) => (l, i)))
            Come(line, TranslateTransform.YProperty, 10, 240, delay + Math.Min(i, 8) * step);
    }

    private static void Come(UIElement line, DependencyProperty side, double from, double time, double delay)
    {
        var move = new TranslateTransform();
        line.RenderTransform = move;
        Motion.Run(move, side, delay, (0, from, null), (time, 0, Motion.Soft));
        // Без последнего шага анимация держала бы прозрачность и после конца.
        Motion.Run(line, OpacityProperty, delay, () => line.BeginAnimation(OpacityProperty, null), (0, 0, null), (time, 1, Motion.Soft));
    }

    /// <summary>Появление мастера: карточка приподнимается, лапа выглядывает и машет. Кнопка живая с первого кадра.</summary>
    public void Enter()
    {
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, FocusNext);
        CardMove.BeginAnimation(TranslateTransform.YProperty, null);
        foreach (var part in new UIElement[] { Card, Shade, this })
            part.BeginAnimation(OpacityProperty, null);
        if (_still || _model is not { } m)
            return;
        // Место лапы считается от размера карточки, а при первом показе его ещё нет.
        UpdateLayout();
        Motion.Run(CardMove, TranslateTransform.YProperty, 0, (0, 18, null), (240, 0, Motion.Soft));
        Motion.Run(Card, OpacityProperty, 0, (0, 0, null), (240, 1, Motion.Soft));
        Motion.Run(Shade, OpacityProperty, 0, (0, 0, null), (200, 1, Motion.Out));
        if (m.Step != WizardStep.Hello)
            return;
        Paw.Peek();
        Rise(HelloRows, 90, 160);
    }

    /// <summary>Уход, когда настройку не закончили: лапа прячется вниз, карточка за ней.</summary>
    public void Duck(Action done)
    {
        _leaving = true;
        if (_still)
        {
            done();
            return;
        }

        Paw.Duck(Card.Height);
        Motion.Run(CardMove, TranslateTransform.YProperty, 120, (0, 0, null), (200, 18, Motion.In));
        Motion.Run(Card, OpacityProperty, 120, (0, 1, null), (200, 0, Motion.In));
        Motion.Run(Shade, OpacityProperty, 120, done, (0, 1, null), (220, 0, Motion.In));
    }

    /// <summary>Уход после настройки: карточка тает, а лапу забирает главное окно.</summary>
    public void Melt(Action done)
    {
        _leaving = true;
        if (_still)
        {
            done();
            return;
        }

        Paw.Visibility = Visibility.Hidden;
        Motion.Run(Card, OpacityProperty, 0, (0, 1, null), (260, 0, Motion.Out));
        Motion.Run(Shade, OpacityProperty, 0, () =>
        {
            Paw.Visibility = Visibility.Visible;
            done();
        }, (0, 1, null), (320, 0, Motion.Out));
    }

    /// <summary>Где лапа сейчас, в координатах всего мастера.</summary>
    public PawPose PawPlace
    {
        get
        {
            var at = Inside.TranslatePoint(default, this);
            return Paw.Pose with { X = Paw.Pose.X + at.X, Y = Paw.Pose.Y + at.Y };
        }
    }

    public Color PawTint => _model?.IsAllGuarded == true ? (Color)FindResource("Look.WizardFull") : (Color)FindResource("Look.WizardOn");

    // Штамп подлетает, бьёт и отскакивает, а список вздрагивает от удара.
    private void Strike()
    {
        if (_still)
            return;
        KeySplinePair hit = new(new(0.7, 0, 1, 0.6), Motion.Out);
        foreach (var size in new[] { ScaleTransform.ScaleXProperty, ScaleTransform.ScaleYProperty })
            Motion.Run(StampSize, size, 120, (0, 1.5, null), (213, 1.7, Motion.Out), (347, 0.92, hit.In), (448, 1.05, hit.Out), (560, 1, Motion.Out));
        Motion.Run(StampTurn, RotateTransform.AngleProperty, 120, (0, 9, null), (213, 12, Motion.Out), (347, -9, hit.In), (448, -6, hit.Out), (560, -7, Motion.Out));
        Motion.Run(StampMove, TranslateTransform.XProperty, 120, (0, 16, null), (213, 20, Motion.Out), (347, 0, hit.In));
        Motion.Run(StampMove, TranslateTransform.YProperty, 120, (0, -40, null), (213, -56, Motion.Out), (347, 0, hit.In));
        Motion.Run(Stamp, OpacityProperty, 120, (0, 0, null), (213, 1, Motion.Out));
        foreach (var move in new[] { ListMove, TicksMove })
            Motion.Run(move, TranslateTransform.YProperty, 470, (0, 0, null), (64, 4, Motion.Out), (160, 0, Motion.Out));
    }

    private readonly record struct KeySplinePair(System.Windows.Media.Animation.KeySpline In, System.Windows.Media.Animation.KeySpline Out);

    // Список сам идёт за текущей строкой, пока его не прокрутили руками.
    private void Follow()
    {
        if (_scrolled || _model?.Rows.FirstOrDefault(r => r.IsCurrent) is not { } row)
            return;
        (GuardRows.ItemContainerGenerator.ContainerFromItem(row) as FrameworkElement)?.BringIntoView(new Rect(0, 0, 1, 96));
    }

    private void OnWheel(object sender, MouseWheelEventArgs e) => _scrolled = true;

    // ---- Фокус и кнопки ----

    // Esc то же, что крестик, а в вопросе «закрыть?» он возвращает к настройке.
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Key != System.Windows.Input.Key.Escape || _model is not { } m)
            return;
        e.Handled = true;
        if (m.IsQuitting)
            m.Stay();
        else
            m.Quit();
    }

    private void FocusNext()
    {
        if (_model is not { } m || !IsVisible || _leaving)
            return;
        UIElement target = m.IsQuitting ? StayButton
            : m.Step switch
            {
                WizardStep.Pin => Pin,
                WizardStep.Check => Key,
                WizardStep.Search => BackButton,
                WizardStep.Guard when m.CanRestart => RestartButton,
                WizardStep.Guard when m.IsAsking => LaterButton,
                _ => Next,
            };
        target.Focus();
    }

    // Кнопку с фокусом могли спрятать, и WPF отдаёт его окну: клавиатура бы замолчала.
    private void KeepFocus()
    {
        if (!IsKeyboardFocusWithin || Keyboard.FocusedElement is UIElement { IsVisible: false } or UIElement { IsEnabled: false })
            FocusNext();
    }

    private void FocusField()
    {
        if (_model!.Step == WizardStep.Check)
        {
            Key.Focus();
            Key.SelectAll();
            return;
        }

        var field = _model.BadField == 0 ? Pin : Again;
        field.Focus();
        field.SelectAll();
    }

    private void OnDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            Window.GetWindow(this)?.DragMove();
    }

    private void OnDigitsOnly(object sender, TextCompositionEventArgs e) => e.Handled = !e.Text.All(char.IsAsciiDigit);

    private void OnGroup(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not GroupRow row)
            return;
        _model?.Toggle(row.Key);
        // Список собран заново, а фокус должен остаться на той же группе.
        ChooseRows.UpdateLayout();
        var index = _model?.Table.ToList().FindIndex(r => r is GroupRow g && g.Key == row.Key) ?? -1;
        if (index >= 0 && ChooseRows.ItemContainerGenerator.ContainerFromIndex(index) is ContentPresenter { } line && VisualTreeHelper.GetChildrenCount(line) > 0)
            (VisualTreeHelper.GetChild(line, 0) as UIElement)?.Focus();
    }

    private void OnShowKey(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not KeyRow key)
            return;
        try
        {
            using var explorer = Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{key.FullPath}\"") { UseShellExecute = false });
        }
        catch (Win32Exception)
        {
            // Проводник не запустился: путь всё равно виден в строке.
        }
    }

    private void OnCopyKey(object sender, RoutedEventArgs e)
    {
        if (_model?.RecoveryKey is { } key)
            Tell(Loc.T(SecretClipboard.Copy(key) ? "Key_Copied" : "Alert_CopyFailed"));
    }

    private void OnSaveKey(object sender, RoutedEventArgs e)
    {
        if (_model?.RecoveryKey is { } key && Window.GetWindow(this) is { } window && PinWindow.SaveKeyFile(key, window) is { } told)
            Tell(told);
    }

    private void Tell(string text) => Told.Text = _model!.Told = text;

    private async void OnNext(object sender, RoutedEventArgs e)
    {
        if (_model is not { } m)
            return;
        var check = m.Step == WizardStep.Check;
        await m.NextAsync(check ? Key.Text : Pin.Password, Again.Password);
    }

    private void OnBack(object sender, RoutedEventArgs e) => _model?.Back();
    private void OnQuit(object sender, RoutedEventArgs e) => _model?.Quit();
    private void OnStay(object sender, RoutedEventArgs e) => _model?.Stay();
    private void OnLeave(object sender, RoutedEventArgs e) => _model?.Leave();
    private void OnLater(object sender, RoutedEventArgs e) => _model?.Later();
    private void OnSelf(object sender, RoutedEventArgs e) => _model?.SelfClose();

    private async void OnRestart(object sender, RoutedEventArgs e)
    {
        if (_model is { } m)
            await m.RestartAsync();
    }
}
