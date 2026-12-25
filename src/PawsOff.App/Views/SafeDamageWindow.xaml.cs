using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PawsOff.App.ViewModels;
using PawsOff.Core;

namespace PawsOff.App.Views;

/// <param name="Again">Спасти не вышло по причине, которая пройдёт: место кончилось или сейф закрылся. Такой файл не удаляем.</param>
public sealed record SafeDamageRow(string Path, string Name, string State = "", bool Again = false)
{
    public string ShowName => Loc.F("SafeDamage_ShowName", Name);
    public override string ToString() => State.Length > 0 ? $"{Name}: {State}" : Name;
}

/// <summary>Файлы сейфа, которые не читаются: что случилось, что можно спасти, и удалить остальное.</summary>
public partial class SafeDamageWindow : Window
{
    private readonly string _view;
    private readonly CancellationTokenSource _stop = new();
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly int _nameless;
    private List<SafeDamageRow> _rows;
    private SafeRescue? _work;
    private bool _asking, _tried, _saved;

    /// <param name="damaged">Сколько всего не читается: у части может не читаться и имя.</param>
    public SafeDamageWindow(string view, IReadOnlyList<string> files, int damaged)
    {
        (_view, _nameless) = (view, Math.Max(0, damaged - files.Count));
        _rows = [.. files.Select(f => new SafeDamageRow(Path.Combine(view, f), EventText.Visible(f)))];
        InitializeComponent();
        using (var icon = typeof(SafeDamageWindow).Assembly.GetManifestResourceStream("safe.ico")!)
            SafeMark.Source = BitmapDecoder.Create(icon, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames.First(f => f.PixelWidth == 64);
        _tick.Tick += (_, _) => Extra.Text = Loc.F("SafeDamage_Runs", (int)((_work?.Part ?? 0) * 100));
        Closed += (_, _) =>
        {
            _tick.Stop();
            _stop.Cancel();
        };
        Ask(false);
    }

    /// <summary>Сейф закрыт: имена его файлов на экране не оставляем. Начатое скажет само, что не вышло.</summary>
    public void Locked()
    {
        if (_work is null)
            Close();
    }

    // Обычный вид окна или вопрос перед удалением.
    private void Ask(bool delete)
    {
        _asking = delete;
        Heading.Text = delete ? Loc.F("SafeDamage_Ask", _rows.Count(r => !r.Again)) : _tried ? Loc.T(_saved ? "SafeDamage_Saved" : "SafeDamage_NotSaved") : Loc.F("SafeDamage_Title", _rows.Count + _nameless);
        Note.Text = Loc.T(delete ? "SafeDamage_AskNote" : _tried ? _saved ? "SafeDamage_SavedNote" : "SafeDamage_NotSavedNote" : "SafeDamage_Note");
        Extra.Text = !delete && _nameless > 0 ? Loc.F("SafeDamage_Nameless", _nameless) : "";
        List.ItemsSource = delete ? _rows.Where(r => !r.Again) : _rows;
        Rescue.Content = Loc.T(delete ? "SafeDamage_AskYes" : _tried ? "SafeDamage_Again" : "SafeDamage_Rescue");
        Rescue.Visibility = delete || !_tried || _rows.Exists(r => r.Again) ? Visibility.Visible : Visibility.Collapsed;
        Remove.Content = Loc.T("SafeDamage_Remove");
        Remove.Visibility = delete || _rows.TrueForAll(r => r.Again) ? Visibility.Collapsed : Visibility.Visible;
        ListPanel.Visibility = Buttons.Visibility = _rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        No.Content = Loc.T(delete ? "Pin_Cancel" : "SafeDamage_Later");
        No.IsEnabled = Buttons.IsEnabled = true;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        NativeWindow.RoundCorners(handle);
        NativeWindow.HideFromCapture(handle);
    }

    private void OnDrag(object sender, MouseButtonEventArgs e) => DragMove();
    private void OnRemove(object sender, RoutedEventArgs e) => Ask(true);

    private void OnShow(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SafeDamageRow row)
            Explorer.Select(row.Path);
    }

    private void OnNo(object sender, RoutedEventArgs e)
    {
        if (_work is not null)
        {
            _stop.Cancel();
            No.IsEnabled = false;
        }
        else if (_asking)
            Ask(false);
        else
            Close();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_work is not null)
        {
            e.Cancel = true;
            _stop.Cancel();
        }

        base.OnClosing(e);
    }

    private async void OnRescue(object sender, RoutedEventArgs e)
    {
        // Нажатие ждёт своей очереди, и окно за это время успевают закрыть.
        if (_work is not null || _stop.IsCancellationRequested)
            return;
        var work = _work = new();
        Buttons.IsEnabled = false;
        No.Content = Loc.T("Safe_CheckStop");
        _tick.Start();
        if (_asking)
        {
            var left = await Task.Run(() => PlainRights.Run(() => _rows.Where(r => r.Again || !work.Delete(r.Path, _stop.Token)).ToList()));
            Finish();
            Deleted(left);
        }
        else
        {
            var word = Loc.T("SafeDamage_Word");
            // Второй заход только за теми, что не вышли: у остальных копия уже есть.
            var rows = await Task.Run(() => PlainRights.Run(() => _rows.Select(r => (Row: r, Result: _tried && !r.Again ? null : work.Run(r.Path, word, _stop.Token))).ToList()));
            Finish();
            Rescued([.. rows.Select(r => r.Result is { } done ? r.Row with { State = StateOf(done), Again = done.State is SafeRescueState.Full or SafeRescueState.Failed } : r.Row)],
                _saved || rows.Exists(r => r.Result?.State == SafeRescueState.Saved));
        }
    }

    private void Finish()
    {
        _tick.Stop();
        _work = null;
        if (_stop.IsCancellationRequested)
            Close();
    }

    public static string StateOf(SafeRescueResult result) => result.State switch
    {
        // 99,96 % не округляем до «всё цело»: потеря есть.
        SafeRescueState.Saved => Loc.F("SafeRescue_Saved", (Math.Floor(1000.0 * result.Read / result.Total) / 10).ToString("0.#", Loc.Culture), EventText.Visible(Path.GetFileName(result.Copy!))),
        _ => Loc.T("SafeRescue_" + result.State),
    };

    /// <param name="saved">Хоть что-то вышло.</param>
    public void Rescued(List<SafeDamageRow> rows, bool saved)
    {
        (_rows, _tried, _saved) = (rows, true, saved);
        Ask(false);
    }

    /// <param name="left">Что не удалилось.</param>
    public void Deleted(List<SafeDamageRow> left)
    {
        _rows = [.. left.Select(r => r with { State = Loc.T("SafeDamage_Kept") })];
        Ask(false);
        Heading.Text = Loc.T(left.Count == 0 ? "SafeDamage_Gone" : "SafeDamage_Left");
        Note.Text = left.Count == 0 ? Loc.T("SafeDamage_GoneNote") : "";
        Note.Visibility = left.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Buttons.Visibility = Visibility.Collapsed;
        No.Content = Loc.T("SafeMove_Close");
    }
}
