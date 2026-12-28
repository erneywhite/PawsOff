using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using PawsOff.App.Backend;
using PawsOff.App.ViewModels;
using PawsOff.Core;

namespace PawsOff.App.Views;

/// <summary>Расстаться с сейфом: расшифровать файлы в обычную папку или оставить как есть.</summary>
public partial class SafeLeaveWindow : Window
{
    // Недолго: если окно закроют силой, сейф не должен остаться открытым. По ходу дела продлеваем.
    private const int Shown = 50, Minutes = 15;
    private const string Bin = "$RECYCLE.BIN";

    private enum Step { Choice, Where, Run, Over }

    private readonly SafeViewModel _safe;
    private readonly ISafeClient _client;
    private readonly SafeHold _hold;
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private CancellationTokenSource _stop = new();
    private SafeMover? _mover;
    private Task? _work;
    private long _bytes;
    private Step _step;
    private bool _busy, _again, _left;
    private string _where;

    /// <summary>Человек решил оставить файлы зашифрованными.</summary>
    public event Action? Keeping;

    /// <param name="where">Куда предложить сложить файлы. Папку заведём сами.</param>
    public SafeLeaveWindow(SafeViewModel safe, ISafeClient client, string where)
    {
        (_safe, _client, _where, _hold) = (safe, client, where, new(safe, client));
        InitializeComponent();
        PinField.TypeOnly(Pin);
        Hello.Attach(this, client, Pin, OnHello);
        using (var icon = typeof(SafeLeaveWindow).Assembly.GetManifestResourceStream("safe.ico")!)
            SafeMark.Source = BitmapDecoder.Create(icon, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames.First(f => f.PixelWidth == 64);
        KeepNote.Text = Loc.F("SafeLeave_KeepNote", safe.Info?.Place ?? "");
        _tick.Tick += (_, _) => Tick();
        Closed += (_, _) =>
        {
            _left = true;
            _tick.Stop();
        };
        Show(Step.Choice);
    }

    /// <summary>«Документы» часто лежат в OneDrive, и расшифрованное ушло бы в облако. Поэтому прямо в папке человека.</summary>
    public static string UsualWhere() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Loc.T("SafeLeave_Folder"));

    private void Show(Step step)
    {
        static Visibility If(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
        _step = step;
        ChoicePanel.Visibility = If(step == Step.Choice);
        WherePanel.Visibility = If(step == Step.Where);
        RunPanel.Visibility = If(step == Step.Run);
        ListPanel.Visibility = Visibility.Collapsed;
        Ok.Visibility = If(step is Step.Where or Step.Over);
        No.Visibility = Visibility.Visible;
        No.IsEnabled = true;
        Problem.Text = "";
        Heading.Text = Loc.T(step switch { Step.Choice => "SafeLeave_Title", Step.Where => "SafeLeave_WhereTitle", _ => "SafeLeave_Runs" });
        Note.Text = Loc.T(step switch { Step.Choice => "SafeLeave_Note", Step.Where => "SafeLeave_WhereNote", _ => "SafeLeave_RunNote" });
        Note.Visibility = Visibility.Visible;
        Ok.Content = Loc.T("SafeLeave_Ok");
        No.Content = Loc.T(step switch { Step.Where => "SafeLeave_Return", Step.Run => "Safe_CheckStop", _ => "Pin_Cancel" });
        if (step == Step.Where)
        {
            (Where.Text, Where.ToolTip) = (_where, _where);
            CloudNote.Visibility = If(CloudFolders.Roots().Any(c => SafeMover.IsUnder(_where, c)));
            OnHello();
        }

        HelloPanel.Visibility = If(step == Step.Where);
        Allow();
    }

    // Человек переключился между Hello и PIN.
    private void OnHello()
    {
        Problem.Text = "";
        PinMark.Visibility = PinLabel.Visibility = Pin.Visibility = Hello.On ? Visibility.Collapsed : Visibility.Visible;
        Allow();
        FocusPin();
    }

    private void FocusPin() => (Hello.On ? (UIElement)Ok : Pin).Focus();

    private void Allow() => Ok.IsEnabled = !_busy && (_step == Step.Over || Hello.IsReady);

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
    private void OnBack(object sender, RoutedEventArgs e) => Show(Step.Where);

    private void OnKeep(object sender, RoutedEventArgs e)
    {
        Close();
        Keeping?.Invoke();
    }

    private void OnOther(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { AddToRecent = false };
        if (dialog.ShowDialog(this) == true)
            Choose(dialog.FolderName);
    }

    /// <summary>Человек показал папку.</summary>
    public void Choose(string folder)
    {
        if (new[] { _safe.Info?.View, _safe.Info?.Place }.Any(own => SafeMover.IsUnder(folder, own)))
        {
            Problem.Text = Loc.T("SafeLeave_BadWhere");
            return;
        }

        _where = folder;
        Show(Step.Where);
    }

    private void OnNo(object sender, RoutedEventArgs e)
    {
        if (_step == Step.Run)
        {
            _stop.Cancel();
            No.IsEnabled = false;
        }
        else if (_step == Step.Where && !_busy)
            Show(Step.Choice);
        else if (!_busy)
            Close();
        else
            _client.DropHello();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // И пока проверяется PIN: иначе расшифровка пошла бы уже без окна.
        if (_step == Step.Run || _busy)
        {
            e.Cancel = true;
            _stop.Cancel();
            _client.DropHello();
        }

        base.OnClosing(e);
    }

    /// <summary>Windows завершает сеанс: недописанную копию надо успеть убрать.</summary>
    public void Halt()
    {
        _stop.Cancel();
        _work?.Wait(3000);
    }

    private async void OnOk(object sender, RoutedEventArgs e)
    {
        // Нажатие ждёт своей очереди, и окно за это время успевают закрыть.
        if (_busy || _left)
            return;
        if (_step == Step.Over)
        {
            if (_again)
                Show(Step.Where);
            else
            {
                Explorer.OpenFolder(_where);
                Close();
            }

            return;
        }

        _busy = true;
        _stop = new();
        Allow();
        Problem.Text = "";
        var was = _safe.IsOpen;
        try
        {
            var opened = await Hello.AskAsync(Problem, pin => _client.OpenAsync(pin, Minutes));
            Pin.Clear();
            if (!opened.Success)
            {
                Problem.Text = opened.Pin.Outcome == PinOutcome.Ok ? SafeText.Problem(opened.Problem) : Hello.Refusal(opened.Pin) ?? PinText.Refusal(opened.Pin);
                FocusPin();
                return;
            }

            await RunAsync(was);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            // Без урезанных прав не переносим.
            _tick.Stop();
            _safe.Close();
            Over(new(0, [], [], SafeMoveStop.None), refusal: ex.Message);
            _again = true;
        }
        finally
        {
            _busy = false;
            Allow();
        }
    }

    /// <param name="was">Сейф был открыт и до нас: не вышло, так и оставим.</param>
    private async Task RunAsync(bool was)
    {
        // Ответ на PIN приходит раньше, чем новость о том, что сейф открыт.
        for (var i = 0; i < 50 && !_safe.IsOpen; i++)
            await Task.Delay(100);
        if (_safe.Info?.View is not { } view)
            return;
        var stop = _stop;
        Show(Step.Run);
        Current.Text = Loc.T("SafeMove_Counting");
        Bar.Value = 0;
        var mover = _mover = new(_where);
        Interlocked.Exchange(ref _bytes, 0);
        _tick.Start();
        var work = Task.Run(() => PlainRights.Run(() =>
        {
            string[] files;
            try
            {
                files = [.. Directory.EnumerateFileSystemEntries(view).Where(f => !Path.GetFileName(f).Equals(Bin, StringComparison.OrdinalIgnoreCase))];
                Interlocked.Exchange(ref _bytes, SafeMover.Count(files, stop.Token).Bytes);
                Directory.CreateDirectory(_where);
            }
            catch (OperationCanceledException)
            {
                return new SafeMoveResult(0, [], [], SafeMoveStop.Asked);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new SafeMoveResult(0, [], [], SafeMoveStop.Safe);
            }

            return mover.Run(files, stop.Token);
        }));
        _work = work;
        var result = await work;
        _tick.Stop();
        _mover = null;
        if (!_safe.IsOpen)
        {
            // Дальше каждый файл «не нашёлся», и список причин был бы враньём.
            Over(result with { Problems = [] }, closed: true);
            return;
        }

        if (result is not { Problems.Count: 0, Stop: SafeMoveStop.None })
        {
            if (!was)
                _safe.Close();
            Over(result);
            return;
        }

        Current.Text = Loc.T("SafeLeave_Erasing");
        No.IsEnabled = false;
        var gone = SafeResult.Unavailable;
        for (var i = 0; i < 20; i++)
        {
            // Проводник ещё держит папку сейфа открытой.
            gone = await _client.RemoveEmptyAsync();
            if (gone.Problem != SafeProblem.Busy)
                break;
            await Task.Delay(500);
        }

        Over(result, refusal: gone.Success ? null : SafeText.Refusal(gone));
    }

    private void Tick()
    {
        if (_mover is not { } mover)
            return;
        if (mover.Current.Length > 0)
            Current.Text = EventText.Visible(mover.Current);
        if (Interlocked.Read(ref _bytes) is > 0 and var bytes)
            Bar.Value = Math.Min(1, mover.Passed / 2.0 / bytes);
        _hold.Keep();
    }

    /// <summary>Показать итог.</summary>
    /// <param name="closed">Сейф закрылся посреди дела.</param>
    /// <param name="refusal">Файлы забрали, а стереть пустой сейф не вышло.</param>
    public void Over(SafeMoveResult result, bool closed = false, string? refusal = null)
    {
        Show(Step.Over);
        var all = result is { Problems.Count: 0, Stop: SafeMoveStop.None } && !closed;
        _again = !all;
        Heading.Text = Loc.T(!all ? "SafeLeave_Part" : refusal is null ? "SafeLeave_Done" : "SafeLeave_Taken");
        Note.Text = Loc.F("SafeLeave_Files", result.Files, _where) + (all ? "" : " " + Loc.T("SafeLeave_Rest"));
        Problem.Text = refusal ?? (closed ? Loc.T("SafeLeave_StopClosed") : result.Stop == SafeMoveStop.None ? "" : Loc.T("SafeLeave_Stop" + result.Stop));
        if (result.Problems.Count > 0)
        {
            ListPanel.Visibility = Visibility.Visible;
            List.ItemsSource = result.Problems.Take(Shown).Select(p => new SafeMoveRow(p.Path, EventText.Visible(Path.GetFileName(p.Path)),
                Loc.T(p.Kind == SafeMoveTrouble.Unread ? "SafeLeave_Unread" : "SafeMoveTrouble_" + p.Kind)))
                .Concat(result.Problems.Count > Shown ? [new("", Loc.F("Toast_More", result.Problems.Count - Shown))] : []).ToList();
        }

        Ok.Content = Loc.T(all ? "SafeLeave_Show" : "SafeLeave_Again");
        No.Content = Loc.T(all ? "SafeMove_Close" : "SafeDamage_Later");
        Allow();
        Ok.Focus();
    }

    public void ShowRunning(string name, double part)
    {
        Show(Step.Run);
        (Current.Text, Bar.Value) = (name, part);
    }
}
