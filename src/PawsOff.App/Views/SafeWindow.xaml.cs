using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Win32;
using PawsOff.App.Backend;
using PawsOff.App.ViewModels;
using PawsOff.Core;

namespace PawsOff.App.Views;

/// <summary>Создать сейф или вернуть тот, что остался от прошлой установки.</summary>
public partial class SafeWindow : Window
{
    /// <summary>На столько открываем сейф сразу: PIN только что ввели, а файлы ещё надо положить.</summary>
    private const int FirstMinutes = 15;

    private readonly ISafeClient _client;
    private readonly string _profile;
    private readonly bool _fixed;
    private bool _old, _busy, _touched;
    private string _place = "";

    /// <summary>Сейф на месте.</summary>
    public bool Done { get; private set; }

    /// <param name="profile">Папка человека: в ней сейф и появится.</param>
    /// <param name="known">Сейф известен, но ключ этой Windows к нему не подошёл: папку не выбирают.</param>
    /// <param name="find">Поиск старого сейфа; null, если искать незачем.</param>
    public SafeWindow(ISafeClient client, string profile, string? known = null, Func<string?>? find = null)
    {
        (_client, _profile, _fixed) = (client, profile, known is not null);
        InitializeComponent();
        PinField.TypeOnly(Pin);
        if (known is not null)
            Fill(old: true, known);
        else
            Fill(old: false, SafeFolders.Free(Path.Combine(profile, Loc.Shell("Safe_PlaceName"))));
        Loaded += async (_, _) =>
        {
            Key.Focus();
            if (find is null || known is not null)
                return;
            // Пока искали, человек мог уже выбрать сам.
            if (await Task.Run(find) is { } found && !_touched)
                Fill(old: true, found, isFound: true);
        };
    }

    private void Fill(bool old, string place, bool isFound = false)
    {
        (_old, _place) = (old, place);
        Heading.Text = Loc.T(old ? "SafeOld_Title" : "SafeNew_Title");
        Note.Text = Loc.T(_fixed ? "SafeOld_NoteFixed" : isFound ? "SafeOld_NoteFound" : old ? "SafeOld_Note" : "SafeNew_Note");
        WhereLabel.Text = Loc.T(old ? "SafeOld_Where" : "SafeNew_Where");
        Where.Text = place.Length > 0 ? place : Loc.T("SafeOld_NoFolder");
        Where.ToolTip = place;
        WhereNote.Text = old ? "" : Loc.F("SafeNew_WhereNote", View);
        KeyNote.Text = Loc.T(old ? "SafeOld_KeyNote" : "SafeNew_KeyNote");
        Ok.Content = Loc.T(old ? "SafeOld_Button" : "Safe_Create");
        Turn.Content = Loc.T(old ? "SafeOld_Turn" : "SafeNew_Turn");
        Other.Content = Loc.T(place.Length > 0 ? "Safe_OtherFolder" : "Safe_PickFolder");
        WhereNote.Visibility = old ? Visibility.Collapsed : Visibility.Visible;
        Turn.Visibility = Other.Visibility = _fixed ? Visibility.Collapsed : Visibility.Visible;
        Problem.Text = "";
        Allow();
    }

    // Папка, которую человек увидит в Проводнике.
    private string View => SafeFolders.Free(Path.Combine(_profile, Loc.Shell("Safe_Folder")));

    // Без ключа под рукой сейф не создать: иначе о том, что ключ потерян, узнали бы после поломки Windows.
    private void Allow() => Ok.IsEnabled = !_busy && _place.Length > 0 && AccessGate.IsValidPin(Pin.Password)
        && (_old ? Key.Text.Trim().Length > 0 : RecoveryKey.IsWellFormed(Key.Text));

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        NativeWindow.RoundCorners(handle);
        NativeWindow.HideFromCapture(handle);
    }

    private void OnDrag(object sender, MouseButtonEventArgs e) => DragMove();
    private void OnDigitsOnly(object sender, TextCompositionEventArgs e) => e.Handled = !e.Text.All(char.IsAsciiDigit);
    private void OnNo(object sender, RoutedEventArgs e) => Close();

    private void OnTyped(object sender, RoutedEventArgs e)
    {
        _touched = true;
        Allow();
    }

    private void OnTurn(object sender, RoutedEventArgs e)
    {
        _touched = true;
        Fill(!_old, _old ? SafeFolders.Free(Path.Combine(_profile, Loc.Shell("Safe_PlaceName"))) : "");
    }

    private void OnOther(object sender, RoutedEventArgs e)
    {
        _touched = true;
        var dialog = new OpenFolderDialog { AddToRecent = false };
        if (dialog.ShowDialog(this) == true)
            Choose(dialog.FolderName);
    }

    /// <summary>Человек показал папку.</summary>
    internal void Choose(string folder)
    {
        if (!_old)
            Fill(old: false, SafeFolders.PlaceIn(folder, Loc.Shell("Safe_PlaceName")));
        else if (SafeFolders.SafeIn(folder) is { } place)
            Fill(old: true, place);
        else
            Problem.Text = SafeText.Problem(SafeProblem.NotSafe);
    }

    private async void OnOk(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;
        _busy = true;
        Allow();
        Problem.Text = "";
        var button = Ok.Content;
        Ok.Content = Loc.T("Safe_Working");
        try
        {
            var pin = Pin.Password;
            var result = await _client.CreateAsync(pin, Key.Text, _place, Path.GetFileName(View), _old);
            if (result.Success)
            {
                // Не открылся: сейф всё равно создан, и открыть его можно обычной кнопкой.
                await _client.OpenAsync(pin, FirstMinutes);
                Done = true;
                Close();
                return;
            }

            Problem.Text = result.Pin.Outcome == PinOutcome.Ok ? SafeText.Problem(result.Problem) : PinText.Refusal(result.Pin);
            if (result.Pin.Outcome == PinOutcome.Ok)
            {
                if (result.Problem == SafeProblem.WrongPhrase)
                    Key.Focus();
            }
            else
            {
                Pin.Clear();
                Pin.Focus();
            }
        }
        finally
        {
            _busy = false;
            Ok.Content = button;
            Allow();
        }
    }
}

/// <summary>Почему PIN не подошёл, для окон, где он не главный.</summary>
public static class PinText
{
    public static string Refusal(PinResult result) => result.Outcome switch
    {
        PinOutcome.Wrong => Loc.T(result.AttemptsLeft == 1 ? "Pin_WrongLast" : "Pin_Wrong"),
        PinOutcome.Locked => Loc.F("Pin_Locked", Time(TimeSpan.FromSeconds(result.RetrySeconds))),
        PinOutcome.Expired => Loc.T("Pin_Expired"),
        _ => Loc.T("Pin_Unavailable"),
    };

    public static string Time(TimeSpan left) => left.ToString(left.TotalHours >= 1 ? @"h\:mm\:ss" : @"mm\:ss");
}
