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
    private const int Shown = 5, Minutes = 15, KeepMinutes = 3;

    private readonly SafeViewModel _safe;
    private readonly Backend.ISafeClient _client;
    private readonly IReadOnlyList<string> _files;
    private readonly List<SafeMoveProblem> _refused = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly bool _closed;
    private Task<(int Files, long Bytes)> _count = Task.FromResult((0, 0L));
    private SafeMover? _mover;
    private bool _busy, _over, _extending;
    private DateTimeOffset _keptAt;

    /// <summary>Что ушло целиком: об этих местах Windows ещё помнит.</summary>
    public event Action<IReadOnlyList<string>>? Moved;

    /// <param name="first">Человек делает это впервые: рассказать, чего удаление не может.</param>
    public SafeMoveWindow(SafeViewModel safe, Backend.ISafeClient client, IReadOnlyList<string> files, bool first)
    {
        (_safe, _client, _closed) = (safe, client, safe.Info?.Status != SafeStatus.Open);
        string?[] own = [safe.Info?.View, safe.Info?.Place];
        foreach (var file in files)
        {
            if (SafeMover.Refusal(file, own) is { } why)
                _refused.Add(new(file, why));
        }

        _files = [.. files.Except(_refused.Select(r => r.Path))];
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
        Note.Text = Loc.T("SafeMove_Note") + (_closed ? " " + Loc.T("SafeMove_LockNote") : "");
        First.Visibility = first ? Visibility.Visible : Visibility.Collapsed;
        List.ItemsSource = Rows(_files.Select(f => new SafeMoveRow(f, NameOf(f))));
        Total.Text = Loc.T("SafeMove_Counting");
        PinPanel.Visibility = _closed ? Visibility.Visible : Visibility.Collapsed;
        Ok.Content = Loc.T("SafeMove_Ok");
        Allow();
        _tick.Tick += (_, _) => Tick();
        Loaded += async (_, _) =>
        {
            if (_closed)
                Pin.Focus();
            _count = Task.Run(() => SafeMover.Count(_files, _stop.Token));
            try
            {
                var (count, bytes) = await _count;
                Total.Text = Loc.F("SafeMove_Count", count, SizeText(bytes));
            }
            catch (OperationCanceledException)
            {
            }
        };
        Closed += (_, _) =>
        {
            _tick.Stop();
            _stop.Cancel();
        };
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

    private void Allow() => Ok.IsEnabled = _over || !_busy && (!_closed || AccessGate.IsValidPin(Pin.Password));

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

        if (_busy)
            return;
        _busy = true;
        Allow();
        Problem.Text = "";
        try
        {
            if (_closed)
            {
                var opened = await _client.OpenAsync(Pin.Password, Minutes);
                if (!opened.Success)
                {
                    Problem.Text = opened.Pin.Outcome == PinOutcome.Ok ? SafeText.Problem(opened.Problem) : PinText.Refusal(opened.Pin);
                    Pin.Clear();
                    Pin.Focus();
                    return;
                }
            }

            Pin.Clear();
            await RunAsync();
        }
        finally
        {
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
        var result = await Task.Run(() => PlainRights.Run(() => _mover.Run(_files, _stop.Token)));
        _tick.Stop();
        // Открывали сами, сами и закрываем.
        if (_closed)
            _safe.Close();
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
        Keep();
    }

    // Большое переносится дольше, чем открыт сейф. Дальше своего предела страж без PIN не пустит, тогда остановимся.
    private async void Keep()
    {
        if (_extending || _safe.Info is not { Status: SafeStatus.Open, Until: { } until } || until - DateTimeOffset.Now > TimeSpan.FromMinutes(KeepMinutes)
            || DateTimeOffset.Now - _keptAt < TimeSpan.FromSeconds(30))
            return;
        (_extending, _keptAt) = (true, DateTimeOffset.Now);
        await _client.ExtendAsync(Minutes);
        _extending = false;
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
