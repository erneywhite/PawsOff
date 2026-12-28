using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PawsOff.App.ViewModels;
using PawsOff.Core;

namespace PawsOff.App.Views;

/// <param name="Why">Почему не переехал; пусто в списке перед началом.</param>
public sealed record SafeMoveRow(string Path, string Name, string Why = "")
{
    public override string ToString() => Why.Length > 0 ? $"{Name}: {Why}" : Name;
}

/// <summary>«Убрать в сейф»: спрашиваем, переносим и рассказываем, что вышло. Всё в одном окне.</summary>
public partial class SafeMoveWindow : Window
{
    private const int Shown = 5, Minutes = 15;

    private readonly SafeViewModel _safe;
    private readonly Backend.ISafeClient _client;
    private readonly IReadOnlyList<string> _files;
    private readonly IReadOnlyList<SafeMoveProblem> _refused;
    private readonly CancellationTokenSource _stop = new();
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private Task<(int Files, long Bytes)> _count = Task.FromResult((0, 0L));
    private SafeMover? _mover;
    private readonly SafeHold _hold;
    private Task? _work;
    private bool _busy, _over;

    // Пока окно на экране, сейф могли и открыть, и закрыть: смотрим каждый раз.
    private bool NeedsPin => !_safe.IsOpen;

    /// <summary>Что ушло целиком: об этих местах Windows ещё помнит.</summary>
    public event Action<IReadOnlyList<string>>? Moved;

    /// <param name="files">Что можно убрать, и отдельно то, что нельзя: <see cref="SafeMover.Sort"/>.</param>
    /// <param name="first">Человек делает это впервые: рассказать, чего удаление не может.</param>
    public SafeMoveWindow(SafeViewModel safe, Backend.ISafeClient client, IReadOnlyList<string> files, IReadOnlyList<SafeMoveProblem> refused, bool first)
    {
        (_safe, _client, _files, _refused, _hold) = (safe, client, files, refused, new(safe, client));
        InitializeComponent();
        PinField.TypeOnly(Pin);
        using (var icon = typeof(SafeMoveWindow).Assembly.GetManifestResourceStream("safe.ico")!)
            SafeMark.Source = BitmapDecoder.Create(icon, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames.First(f => f.PixelWidth == 64);

        RunPanel.Visibility = Visibility.Collapsed;
        No.Content = Loc.T("Pin_Cancel");
        if (_files.Count == 0)
        {
            Over(new(0, [], [], SafeMoveStop.None));
            return;
        }

        Heading.Text = Loc.T("SafeMove_Title");
        First.Visibility = first ? Visibility.Visible : Visibility.Collapsed;
        List.ItemsSource = Rows(_files.Select(f => new SafeMoveRow(f, NameOf(f))));
        Total.Text = Loc.T("SafeMove_Counting");
        Ok.Content = Loc.T("SafeMove_Ok");
        Hello.Attach(this, client, Pin, OnHello);
        AskPin();
        _safe.PropertyChanged += OnSafe;
        _tick.Tick += (_, _) => Tick();
        Loaded += async (_, _) =>
        {
            if (NeedsPin)
                FocusPin();
            _count = Task.Run(() => SafeMover.Count(_files, _stop.Token));
            try
            {
                var (count, bytes) = await _count;
                Total.Text = Loc.F("SafeMove_Count", count, SizeText(bytes)) + "\n" + From();
            }
            catch (OperationCanceledException)
            {
            }
        };
        Closed += (_, _) =>
        {
            _safe.PropertyChanged -= OnSafe;
            _tick.Stop();
            _stop.Cancel();
        };
    }

    private void OnSafe(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!_busy && !_over)
            AskPin();
    }

    private void FocusPin() => (Hello.On ? (UIElement)Ok : Pin).Focus();

    // Человек переключился между Hello и PIN.
    private void OnHello()
    {
        Problem.Text = "";
        AskPin();
        FocusPin();
    }

    private void AskPin()
    {
        Note.Text = Loc.T("SafeMove_Note") + (NeedsPin ? " " + Loc.T("SafeMove_LockNote") : "");
        PinPanel.Visibility = NeedsPin && !Hello.On ? Visibility.Visible : Visibility.Collapsed;
        HelloPanel.Visibility = NeedsPin ? Visibility.Visible : Visibility.Collapsed;
        Allow();
    }

    // Список прислал не обязательно Проводник: пусть будет видно, откуда берём.
    private string From()
    {
        var folders = _files.Select(f => Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(f))).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToList();
        return folders.Count == 1 ? Loc.F("SafeMove_From", EventText.Visible(folders[0] ?? "")) : Loc.T("SafeMove_FromMany");
    }

    /// <summary>Windows завершает сеанс: недописанную копию надо успеть убрать.</summary>
    public void Halt()
    {
        _stop.Cancel();
        _work?.Wait(3000);
    }

    private static string NameOf(string path) => EventText.Visible(Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } name ? name : path);

    private static IReadOnlyList<SafeMoveRow> Rows(IEnumerable<SafeMoveRow> all)
    {
        var rows = all.ToList();
        return rows.Count <= Shown ? rows : [.. rows.Take(Shown), new("", Loc.F("Toast_More", rows.Count - Shown))];
    }

    public static string SizeText(long bytes) => bytes switch
    {
        >= 1L << 30 => Loc.F("Size_GB", (bytes / (double)(1L << 30)).ToString("0.#", Loc.Culture)),
        >= 1L << 20 => Loc.F("Size_MB", (bytes / (double)(1L << 20)).ToString("0.#", Loc.Culture)),
        _ => Loc.F("Size_KB", ((bytes + 1023) / 1024).ToString(Loc.Culture)),
    };

    private void Allow() => Ok.IsEnabled = _over || !_busy && (!NeedsPin || Hello.IsReady);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        NativeWindow.RoundCorners(handle);
        NativeWindow.HideFromCapture(handle);
    }

    private void OnDrag(object sender, MouseButtonEventArgs e) => DragMove();
    private void OnDigitsOnly(object sender, TextCompositionEventArgs e) => e.Handled = !e.Text.All(char.IsAsciiDigit);
    private void OnTyped(object sender, RoutedEventArgs e) => Allow();

    private void OnNo(object sender, RoutedEventArgs e)
    {
        // Файл, на котором остановили, доводим до ясности сами: копию убираем, исходник остаётся.
        if (_mover is not null && !_over)
        {
            _stop.Cancel();
            No.IsEnabled = false;
            return;
        }

        Close();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_mover is not null && !_over)
        {
            e.Cancel = true;
            _stop.Cancel();
        }

        base.OnClosing(e);
    }

    private async void OnOk(object sender, RoutedEventArgs e)
    {
        if (_over)
        {
            Close();
            return;
        }

        // Нажатие ждёт своей очереди, и окно за это время успевают закрыть.
        if (_busy || _stop.IsCancellationRequested)
            return;
        _busy = true;
        Allow();
        Problem.Text = "";
        var opening = NeedsPin;
        try
        {
            if (opening)
            {
                var opened = await Hello.AskAsync(Problem, pin => _client.OpenAsync(pin, Minutes));
                if (!opened.Success)
                {
                    Problem.Text = opened.Pin.Outcome == PinOutcome.Ok ? SafeText.Problem(opened.Problem) : Hello.Refusal(opened.Pin) ?? PinText.Refusal(opened.Pin);
                    Pin.Clear();
                    FocusPin();
                    return;
                }

                // Пока Windows спрашивала, окно успели закрыть.
                if (_stop.IsCancellationRequested)
                {
                    _safe.Close();
                    return;
                }
            }

            Pin.Clear();
            Hello.Leave();
            await RunAsync();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            // Без урезанных прав не переносим.
            Over(new(0, [], [], SafeMoveStop.None));
            Problem.Text = ex.Message;
        }
        finally
        {
            // Открывали сами, сами и закрываем.
            if (opening && _mover is not null)
                _safe.Close();
            _busy = false;
            Allow();
        }
    }

    private async Task RunAsync()
    {
        if (_safe.Info?.View is not { } view)
            return;
        _mover = new(view);
        ShowRunning("", 0);
        _tick.Start();
        var work = Task.Run(() => PlainRights.Run(() => _mover.Run(_files, _stop.Token)));
        _work = work;
        var result = await work;
        _tick.Stop();
        Over(result);
        if (result.Gone.Count > 0)
            Moved?.Invoke(result.Gone);
    }

    private void Tick()
    {
        if (_mover is not { } mover)
            return;
        Current.Text = EventText.Visible(mover.Current);
        if (_count is { IsCompletedSuccessfully: true, Result.Bytes: > 0 and var bytes })
            Bar.Value = Math.Min(1, mover.Passed / 2.0 / bytes);
        _hold.Keep();
    }

    /// <summary>Показать итог.</summary>
    public void Over(SafeMoveResult result)
    {
        _over = true;
        SafeMoveProblem[] left = [.. _refused, .. result.Problems];
        var all = left.Length == 0 && result.Stop == SafeMoveStop.None;
        Heading.Text = Loc.T(all ? "SafeMove_Done" : result.Files == 0 ? "SafeMove_None" : "SafeMove_Part");
        Note.Text = (result.Files > 0 ? Loc.F("SafeMove_Files", result.Files) : "")
            + (left.Length > 0 ? (result.Files > 0 ? " " : "") + Loc.T("SafeMove_Left") : "");
        Note.Visibility = Note.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Problem.Text = result.Stop == SafeMoveStop.None ? "" : Loc.T("SafeMove_Stop" + result.Stop);
        List.ItemsSource = Rows(left.Select(p => new SafeMoveRow(p.Path, NameOf(p.Path), Loc.T("SafeMoveTrouble_" + p.Kind))));
        ListPanel.Visibility = left.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Total.Visibility = First.Visibility = PinPanel.Visibility = RunPanel.Visibility = No.Visibility = Visibility.Collapsed;
        Ok.Visibility = Visibility.Visible;
        Ok.Content = Loc.T("SafeMove_Close");
        Allow();
        Ok.Focus();
    }

    public void ShowRunning(string name, double part)
    {
        Heading.Text = Loc.T("SafeMove_Runs");
        ListPanel.Visibility = First.Visibility = PinPanel.Visibility = Ok.Visibility = Visibility.Collapsed;
        RunPanel.Visibility = Visibility.Visible;
        No.Content = Loc.T("Safe_CheckStop");
        (Current.Text, Bar.Value) = (name, part);
    }
}
