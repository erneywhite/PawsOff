using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using PawsOff.App.Backend;
using PawsOff.App.ViewModels;
using Microsoft.Win32;
using PawsOff.Core;

namespace PawsOff.App.Views;

/// <summary>Какие плагины какой программы признать своими.</summary>
public sealed record PinRequest(string Id, string Name, IReadOnlyList<KnownModule> Plugins);

/// <summary>PIN: придумать, сменить, выйти из программы, перестать сторожить; и показ ключа восстановления. Проверяет всё служба.</summary>
public partial class PinWindow : Window
{
    public enum Purpose { Create, Change, Exit, NewKey, Skip, Trust, Decoys }

    private const int MaxNames = 4;

    private enum Page { Pin, Key, Check }

    private readonly IGuardClient _client;
    private readonly Purpose _purpose;
    private readonly IReadOnlyList<SkipItem> _skip;
    private readonly PinRequest? _plugins;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private Page _page;
    private DateTime _lockedUntil;
    private string? _key;
    private bool _busy;

    /// <summary>Служба выполнила то, ради чего окно открывали.</summary>
    public bool Done { get; private set; }

    /// <param name="skip">С каких программ снять охрану, для <see cref="Purpose.Skip"/>.</param>
    /// <param name="plugins">Для <see cref="Purpose.Trust"/>.</param>
    public PinWindow(IGuardClient client, Purpose purpose, IReadOnlyList<SkipItem>? skip = null, PinRequest? plugins = null)
    {
        _plugins = plugins;
        _skip = skip ?? [];
        _client = client;
        _purpose = purpose;
        InitializeComponent();
        PinField.TypeOnly(Old, New, Again);
        _timer.Tick += (_, _) => ShowLock();

        var text = "Pin_" + purpose;
        Heading.Text = Loc.T(text + "Title");
        Note.Text = Loc.T(text + "Note");
        if (_skip.Count == 1)
        {
            Heading.Text = Loc.F("Pin_SkipTitle", _skip[0].Name);
        }
        else if (purpose == Purpose.Skip)
        {
            Heading.Text = Loc.T("Pin_SkipTitleMany");
            var names = _skip.Take(MaxNames).Select(s => s.Name).ToList();
            if (_skip.Count > MaxNames)
                names.Add(Loc.F("Pin_SkipMore", _skip.Count - MaxNames));
            Note.Text = string.Join('\n', names) + "\n\n" + Loc.T("Pin_SkipNoteMany");
        }

        if (plugins is not null)
        {
            Heading.Text = Loc.F(plugins.Plugins.Count == 1 ? "Pin_TrustTitle" : "Pin_TrustTitleMany", plugins.Name);
            var files = plugins.Plugins.Take(MaxNames).Select(p => EventText.Visible(EventText.ShortFolder(p.Path))).ToList();
            if (plugins.Plugins.Count > MaxNames)
                files.Add(Loc.F("Pin_SkipMore", plugins.Plugins.Count - MaxNames));
            Note.Text = string.Join('\n', files) + "\n\n" + Loc.F(plugins.Plugins.Count == 1 ? "Pin_TrustNote" : "Pin_TrustNoteMany", plugins.Name);
        }

        OldLabel.Text = Loc.T(purpose == Purpose.Change ? "Pin_Old" : "Pin_Pin");
        Ok.Content = Loc.T(text + "Button");
        No.Content = Loc.T("Pin_Cancel");
        OldPanel.Visibility = Show(purpose != Purpose.Create);
        NewPanel.Visibility = Show(purpose is Purpose.Create or Purpose.Change);
        KeyPanel.Visibility = CommandPanel.Visibility = GroupPanel.Visibility = Told.Visibility = Visibility.Collapsed;
        Loaded += (_, _) => (purpose == Purpose.Create ? New : Old).Focus();
        Closed += (_, _) => _timer.Stop();
    }

    private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        NativeWindow.RoundCorners(handle);
        NativeWindow.HideFromCapture(handle);
    }

    private void OnDrag(object sender, MouseButtonEventArgs e) => DragMove();

    private void OnDigitsOnly(object sender, TextCompositionEventArgs e) => e.Handled = !e.Text.All(char.IsAsciiDigit);

    private void OnNo(object sender, RoutedEventArgs e)
    {
        if (_page == Page.Check)
            ShowKey();
        else
            Close();
    }

    private void OnCopyKey(object sender, RoutedEventArgs e) =>
        Tell(Loc.T(SecretClipboard.Copy(_key!) ? "Key_Copied" : "Alert_CopyFailed"));

    private void OnCopyCommand(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(EmergencyCommand.Text);
            Tell(Loc.T("Key_CommandCopied"));
        }
        catch (ExternalException)
        {
            Tell(Loc.T("Alert_CopyFailed"));
        }
    }

    private void OnSaveKey(object sender, RoutedEventArgs e)
    {
        if (SaveKeyFile(_key!, this) is { } told)
            Tell(told);
    }

    /// <summary>Спросить, куда, и записать ключ в файл.</summary>
    /// <returns>Что сказать человеку; null, если передумал.</returns>
    internal static string? SaveKeyFile(string key, Window owner)
    {
        var dialog = new SaveFileDialog { FileName = Loc.T("Key_FileName"), DefaultExt = ".txt", Filter = "TXT|*.txt", AddToRecent = false };
        if (dialog.ShowDialog(owner) != true)
            return null;
        try
        {
            File.WriteAllText(dialog.FileName, KeyFile(key, DateTime.Now), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            return Loc.T("Key_Saved");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Loc.T("Key_SaveFailed");
        }
    }

    internal static string KeyFile(string key, DateTime now) =>
        Loc.F("Key_FileText", key, EmergencyCommand.Text, Environment.MachineName, now.ToString("d", Loc.Culture)).ReplaceLineEndings("\r\n");

    private void Tell(string text)
    {
        Told.Text = text;
        Told.Visibility = Visibility.Visible;
    }

    private async void OnOk(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;
        _busy = true;
        Ok.IsEnabled = false;
        try
        {
            await NextAsync();
        }
        finally
        {
            _busy = false;
            Ok.IsEnabled = _lockedUntil <= DateTime.UtcNow;
        }
    }

    private async Task NextAsync()
    {
        Problem.Text = "";
        switch (_page)
        {
            case Page.Key:
                ShowCheck();
                return;
            case Page.Check:
                switch ((await _client.ConfirmRecoveryKeyAsync(Group.Text)).Outcome)
                {
                    case PinOutcome.Ok:
                        Done = true;
                        Close();
                        break;
                    case PinOutcome.Wrong:
                        Fail(Loc.T("Key_Wrong"), Group);
                        break;
                    case PinOutcome.NotSet:
                        Fail(Loc.T("Key_Lost"), Group);
                        break;
                    default:
                        Fail(Loc.T("Pin_Unavailable"), Group);
                        break;
                }

                return;
        }

        // Недобранный PIN заведомо неверный: попытку на него не тратим.
        if (_purpose != Purpose.Create && !AccessGate.IsValidPin(Old.Password))
        {
            Fail(Loc.T("Pin_BadFormat"), Old);
            return;
        }

        if (_purpose is Purpose.Create or Purpose.Change)
        {
            if (!AccessGate.IsValidPin(New.Password))
            {
                Fail(Loc.T("Pin_BadFormat"), New);
                return;
            }

            if (AccessGate.IsWeakPin(New.Password))
            {
                Again.Clear();
                Fail(Loc.T("Pin_Weak"), New);
                return;
            }

            if (New.Password != Again.Password)
            {
                Again.Clear();
                Fail(Loc.T("Pin_Different"), Again);
                return;
            }
        }

        var result = _purpose switch
        {
            Purpose.Exit => await _client.PauseGuardAsync(Old.Password),
            Purpose.Skip => await _client.SkipProgramsAsync([.. _skip.Select(s => s.Id)], Old.Password),
            Purpose.Trust => await _client.TrustPluginsAsync(_plugins!.Id, [.. _plugins.Plugins.Select(p => p.Hash)], Old.Password),
            Purpose.Decoys => await _client.RemoveDecoysAsync(Old.Password),
            Purpose.NewKey => await _client.NewRecoveryKeyAsync(Old.Password),
            Purpose.Change => await _client.SetPinAsync(Old.Password, New.Password),
            _ => await _client.SetPinAsync(null, New.Password),
        };
        if (result.Outcome != PinOutcome.Ok)
        {
            Refuse(result);
            return;
        }

        if (result.RecoveryKey is { } key)
        {
            _key = key;
            ShowKey();
            return;
        }

        Done = true;
        Close();
    }

    private void ShowKey()
    {
        _page = Page.Key;
        Heading.Text = Loc.T("Key_Title");
        Note.Text = Loc.T("Key_Note");
        OldPanel.Visibility = NewPanel.Visibility = GroupPanel.Visibility = Visibility.Collapsed;
        KeyPanel.Visibility = CommandPanel.Visibility = Visibility.Visible;
        Problem.Text = "";
        var groups = _key!.Split('-');
        KeyText.Text = string.Join(" ", groups[..4]) + "\n" + string.Join(" ", groups[4..]);
        Ok.Content = Loc.T("Key_Written");
        No.Content = Loc.T("Pin_Cancel");
    }

    private void ShowCheck()
    {
        _page = Page.Check;
        Heading.Text = Loc.T("Key_CheckTitle");
        Note.Text = Loc.T(_purpose == Purpose.Create ? "Key_CheckNote" : "Key_CheckNoteNew");
        KeyPanel.Visibility = CommandPanel.Visibility = Told.Visibility = Visibility.Collapsed;
        GroupPanel.Visibility = Visibility.Visible;
        Ok.Content = Loc.T("Key_Done");
        No.Content = Loc.T("Key_Back");
        Group.Clear();
        Group.Focus();
    }

    private void Refuse(PinResult result)
    {
        Old.Clear();
        switch (result.Outcome)
        {
            case PinOutcome.Wrong:
                Fail(Loc.T(result.AttemptsLeft == 1 ? "Pin_WrongLast" : "Pin_Wrong"), Old);
                break;
            case PinOutcome.Locked:
                _lockedUntil = DateTime.UtcNow.AddSeconds(result.RetrySeconds);
                _timer.Start();
                ShowLock();
                break;
            case PinOutcome.Expired:
                Fail(Loc.T("Pin_Expired"), Old);
                break;
            default:
                Fail(Loc.T("Pin_Unavailable"), Old);
                break;
        }
    }

    private void ShowLock()
    {
        var left = _lockedUntil - DateTime.UtcNow;
        var locked = left > TimeSpan.Zero;
        Old.IsEnabled = !locked;
        Ok.IsEnabled = !locked && !_busy;
        Problem.Text = locked ? Loc.F("Pin_Locked", left.ToString(left.TotalHours >= 1 ? @"h\:mm\:ss" : @"mm\:ss")) : "";
        if (!locked)
        {
            _timer.Stop();
            Old.Focus();
        }
    }

    private void Fail(string text, Control field)
    {
        Problem.Text = text;
        field.Focus();
    }
}
