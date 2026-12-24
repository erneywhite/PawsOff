using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using PawsOff.App.ViewModels;

namespace PawsOff.App.Views;

/// <summary>Своё уведомление у часов. Что и сколько показывать, решает <see cref="ToastQueue"/>.</summary>
public partial class ToastWindow : Window
{
    private const double Angle = -10, HiddenPaw = 76, Edge = 16;
    private static readonly KeySpline Soft = new(0.2, 0.8, 0.3, 1), Out = new(0, 0, 0.58, 1), In = new(0.42, 0, 1, 1);
    // Пока уведомления нет, редкой проверки хватает: ждём конца игры или 15 секунд на починку.
    private static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(33), Slow = TimeSpan.FromMilliseconds(500);

    private readonly ToastQueue _queue;
    private readonly Action<ToastAction, Toast> _act;
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Normal);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private TimeSpan _last;
    private Swipe? _swipe;
    private bool _swiped;
    private int _closing;

    private static bool Animated => SystemParameters.ClientAreaAnimation;

    /// <param name="act">Кнопки, которые открывают главное окно.</param>
    public ToastWindow(ToastQueue queue, Action<ToastAction, Toast> act)
    {
        _queue = queue;
        _act = act;
        InitializeComponent();
        AutomationProperties.SetLiveSetting(Heading, AutomationLiveSetting.Polite);
        queue.Changed += OnChanged;
        _timer.Tick += (_, _) => OnTick();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        NativeWindow.NeverActivate(new WindowInteropHelper(this).Handle);
    }

    /// <summary>В очереди что-то появилось: пора следить за временем.</summary>
    public void Wake()
    {
        if (!_queue.NeedsTick)
            return;
        _timer.Interval = _queue.Current is null ? Slow : Fast;
        if (_timer.IsEnabled)
            return;
        _last = _clock.Elapsed;
        _timer.Start();
    }

    private void OnTick()
    {
        var now = _clock.Elapsed;
        _queue.Tick(now - _last, Body.IsMouseOver || _swipe is not null);
        _last = now;
        LifeScale.ScaleX = _queue.Left ?? 0;
        if (_queue.NeedsTick)
            _timer.Interval = _queue.Current is null ? Slow : Fast;
        else
            _timer.Stop();
    }

    private void OnChanged(ToastChange change)
    {
        if (_queue.Current is not { } toast)
        {
            Leave();
            return;
        }

        var hadPaw = Paw.Visibility == Visibility.Visible && DataContext is not null;
        Fill(ToastView.For(toast));
        if (change is ToastChange.Shown or ToastChange.Returned || !IsVisible)
            Enter();
        else if (Paw.Visibility == Visibility.Visible && Animated)
        {
            if (!hadPaw)
                RaisePaw(TimeSpan.Zero);
            // Лапа ещё в движении: начали бы сверху, и она дёрнулась бы.
            else if (change == ToastChange.Bumped && Peek.Y < 1)
                Animate(Peek, TranslateTransform.YProperty, TimeSpan.Zero, (0, 0, null), (81, 12, Out), (180, 0, Out));
        }

        Wake();
        // Окно не берёт фокус, поэтому экранному диктору о нём надо сказать.
        if (change is not (ToastChange.Bumped or ToastChange.Returned))
            UIElementAutomationPeer.CreatePeerForElement(Heading)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    /// <summary>Содержимое без движения, отдельно для снимков в тестах.</summary>
    public void Fill(ToastView view)
    {
        DataContext = view;
        // Экранный диктор зачитывает только заголовок, поэтому в его имени весь текст.
        AutomationProperties.SetName(Heading, string.Join(". ",
            [view.Title, .. view.Rows.Select(r => r.ToString()), .. new[] { view.Extra, view.Note }.Where(t => t.Length > 0)]));
        Paw.Visibility = view.HasPaw ? Visibility.Visible : Visibility.Collapsed;
        LifeTrack.Visibility = Animated && view.HasTimer ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Enter()
    {
        _closing++;
        _swiped = false;
        StopSwipe();
        Settle();
        LifeScale.ScaleX = 1;
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width;
        Top = area.Bottom - Height;
        Show();
        // Полноэкранная программа тоже бывает поверх всех: встаём над ней, фокус не трогаем.
        Topmost = false;
        Topmost = true;
        if (!Animated)
            return;
        Animate(Slide, TranslateTransform.XProperty, TimeSpan.Zero, (0, Edge, null), (180, 0, Out));
        Animate(Body, OpacityProperty, TimeSpan.Zero, (0, 0, null), (180, 1, Out));
        RaisePaw(TimeSpan.FromMilliseconds(100));
    }

    private void RaisePaw(TimeSpan delay)
    {
        Animate(Peek, TranslateTransform.YProperty, delay, (0, HiddenPaw, null), (320, 0, Soft));
        Animate(Lean, RotateTransform.AngleProperty, delay, (0, 0, null), (273, Angle * 1.35, Soft), (420, Angle, Soft));
    }

    // Лапа прячется за карточку, потом карточка отъезжает. Смахнутая уезжает вслед за рукой вместе с лапой.
    private void Leave()
    {
        StopSwipe();
        if (!Animated || !IsVisible)
        {
            Hide();
            return;
        }

        var id = ++_closing;
        if (_swiped)
        {
            Animate(Slide, TranslateTransform.XProperty, TimeSpan.Zero, (0, Slide.X, null), (160, 400, In));
            Animate(Body, OpacityProperty, TimeSpan.Zero, (0, Body.Opacity, null), (160, 0, In));
        }
        else
        {
            Animate(Peek, TranslateTransform.YProperty, TimeSpan.Zero, (0, Peek.Y, null), (140, HiddenPaw, In));
            Animate(Slide, TranslateTransform.XProperty, TimeSpan.FromMilliseconds(100), (0, Slide.X, null), (140, Slide.X + Edge, In));
            Animate(Body, OpacityProperty, TimeSpan.FromMilliseconds(100), (0, Body.Opacity, null), (140, 0, In));
        }

        var wait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        wait.Tick += (_, _) =>
        {
            wait.Stop();
            // За это время могло прийти новое уведомление.
            if (id == _closing && _queue.Current is null)
                Hide();
        };
        wait.Start();
    }

    /// <summary>Снять все движения: иначе последнее держит своё значение поверх нового.</summary>
    private void Settle()
    {
        Slide.BeginAnimation(TranslateTransform.XProperty, null);
        Peek.BeginAnimation(TranslateTransform.YProperty, null);
        Lean.BeginAnimation(RotateTransform.AngleProperty, null);
        Lag.BeginAnimation(RotateTransform.AngleProperty, null);
        Body.BeginAnimation(OpacityProperty, null);
        (Slide.X, Peek.Y, Lean.Angle, Lag.Angle, Body.Opacity) = (0, 0, Angle, 0, 1);
    }

    private static void Animate(IAnimatable target, DependencyProperty property, TimeSpan delay, params (double At, double Value, KeySpline? Spline)[] frames)
    {
        var move = new DoubleAnimationUsingKeyFrames();
        foreach (var (at, value, spline) in frames)
        {
            var time = delay + TimeSpan.FromMilliseconds(at);
            // До начала держим первое значение, иначе лапа мелькнёт уже поднятой.
            if (spline is null)
            {
                move.KeyFrames.Add(new DiscreteDoubleKeyFrame(value, TimeSpan.Zero));
                move.KeyFrames.Add(new DiscreteDoubleKeyFrame(value, time));
            }
            else
            {
                move.KeyFrames.Add(new SplineDoubleKeyFrame(value, time, spline));
            }
        }

        target.BeginAnimation(property, move);
    }

    private void OnTrackSize(object sender, SizeChangedEventArgs e) =>
        LifeTrack.Clip = new RectangleGeometry(new Rect(e.NewSize), Card.CornerRadius.TopLeft, Card.CornerRadius.TopLeft);

    private void OnClose(object sender, RoutedEventArgs e) => _queue.Dismiss();

    private void OnAction(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not ToastButton button || _queue.Current is not { } toast)
            return;
        switch (button.Action)
        {
            case ToastAction.Mute:
                _queue.Mute();
                break;
            case ToastAction.Unmute:
                _queue.Unmute();
                break;
            default:
                _queue.Hide();
                _act(button.Action, toast);
                break;
        }
    }

    // Кнопки сами забирают нажатие, поэтому смахивание с них не начнётся.
    private void OnDown(object sender, MouseButtonEventArgs e)
    {
        if (_queue.Current is null || e.OriginalSource is not Visual source || source is ButtonBase)
            return;
        var at = e.GetPosition(this);
        _swipe = new Swipe(at.X, at.Y, _clock.Elapsed);
        Body.CaptureMouse();
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        if (_swipe is not { } swipe)
            return;
        var at = e.GetPosition(this);
        var before = swipe.IsActive;
        swipe.Move(at.X, at.Y, _clock.Elapsed);
        if (!swipe.IsActive)
            return;
        if (!before)
            Settle();
        Slide.X = swipe.Offset;
        Lag.Angle = Swipe.Lag(swipe.Offset);
        Body.Opacity = Swipe.Fade(swipe.Offset);
    }

    private void OnUp(object sender, MouseButtonEventArgs e)
    {
        if (_swipe is not { } swipe)
            return;
        var away = swipe.Release(e.GetPosition(this).X, _clock.Elapsed);
        StopSwipe();
        if (away)
        {
            _swiped = true;
            _queue.Dismiss();
        }
        else if (swipe.IsActive)
        {
            ComeBack();
        }
    }

    // Мышь отобрало другое окно: карточка возвращается на место.
    private void OnLost(object sender, MouseEventArgs e)
    {
        if (_swipe is not { IsActive: var active })
            return;
        _swipe = null;
        if (active)
            ComeBack();
    }

    private void StopSwipe()
    {
        _swipe = null;
        if (Body.IsMouseCaptured)
            Body.ReleaseMouseCapture();
    }

    private void ComeBack()
    {
        if (!Animated)
        {
            Settle();
            return;
        }

        Animate(Slide, TranslateTransform.XProperty, TimeSpan.Zero, (0, Slide.X, null), (200, 0, Soft));
        Animate(Lag, RotateTransform.AngleProperty, TimeSpan.Zero, (0, Lag.Angle, null), (200, 0, Soft));
        Animate(Body, OpacityProperty, TimeSpan.Zero, (0, Body.Opacity, null), (200, 1, Soft));
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        _queue.Changed -= OnChanged;
        base.OnClosed(e);
    }
}
