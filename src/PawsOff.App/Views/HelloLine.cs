using System.Windows;
using System.Windows.Controls;
using PawsOff.App.Backend;
using PawsOff.Core;
using PawsOff.Ipc;

namespace PawsOff.App.Views;

/// <summary>
/// Ссылка внизу окна, которая переключает его между Windows Hello и PIN. Пока Hello выключен в настройках, её нет, и окно просит PIN.
/// </summary>
public sealed class HelloLine : ContentControl
{
    private readonly Button _link = new();
    private IHelloClient? _client;
    private PasswordBox? _pin;
    private Action? _changed;
    private bool _offered;
    // Кого спросили и кто ещё не ответил.
    private IHelloClient? _waiting;

    public HelloLine()
    {
        Focusable = false;
        HorizontalAlignment = HorizontalAlignment.Left;
        Visibility = Visibility.Collapsed;
        Content = _link;
        _link.FontSize = 13;
        _link.SetResourceReference(StyleProperty, "Look.Link");
        _link.Click += (_, _) => Turn(!On);
    }

    /// <summary>Окно подтверждают через Hello, поля PIN нет.</summary>
    public bool On { get; private set; }

    /// <param name="changed">Показать или спрятать всё, что относится к PIN.</param>
    public void Attach(Window window, IHelloClient client, PasswordBox pin, Action changed)
    {
        (_client, _pin, _changed) = (client, pin, changed);
        _offered = On = client.HelloOn;
        window.Closed += (_, _) => TakeBack();
        Show();
    }

    /// <summary>Убрать запрос Windows, если его вызвало это окно: у соседнего мог быть свой.</summary>
    public void TakeBack() => _waiting?.DropHello();

    /// <summary>На этой странице подтверждать больше нечего.</summary>
    public void Leave()
    {
        _offered = On = false;
        Show();
    }

    public bool IsReady => On || AccessGate.IsValidPin(_pin!.Password);

    private void Turn(bool on)
    {
        On = on;
        _pin!.Clear();
        Show();
        _changed!();
    }

    private void Show()
    {
        Visibility = _offered ? Visibility.Visible : Visibility.Collapsed;
        _link.Content = Loc.T(On ? "Hello_EnterPin" : "Hello_Use");
    }

    /// <summary>Спросить стража, а если выбран Hello, сначала Windows.</summary>
    public async Task<T> AskAsync<T>(TextBlock told, Func<string, Task<T>> ask)
    {
        if (!On)
            return await ask(_pin!.Password);
        return await WaitAsync(told, _client!, () => ask(HelloProof.Ask));
    }

    /// <summary>Пока Windows спрашивает, сказать об этом.</summary>
    public async Task<T> WaitAsync<T>(TextBlock told, IHelloClient client, Func<Task<T>> ask)
    {
        void Signed()
        {
            _waiting = null;
            Dispatcher.BeginInvoke(() => told.Text = "");
        }

        told.SetResourceReference(TextBlock.ForegroundProperty, "Look.Text2");
        told.Text = Loc.T("Hello_Confirm");
        _link.IsEnabled = false;
        client.HelloSigned += Signed;
        _waiting = client;
        try
        {
            return await ask();
        }
        finally
        {
            _waiting = null;
            client.HelloSigned -= Signed;
            _link.IsEnabled = true;
            told.Text = "";
            told.SetResourceReference(TextBlock.ForegroundProperty, "Look.Refused");
        }
    }

    /// <summary>Отказ по вине Hello. Если его сбросили, окно возвращается к PIN.</summary>
    /// <returns>Что сказать; null, если дело не в Hello.</returns>
    public string? Refusal(PinResult result)
    {
        switch (result.Outcome)
        {
            case PinOutcome.HelloRefused:
                return Loc.T("Hello_Refused");
            case PinOutcome.HelloBusy:
                return Loc.T("Hello_Busy");
            case PinOutcome.HelloGone:
                _offered = false;
                Turn(false);
                return Loc.T("Hello_Gone");
            default:
                return null;
        }
    }
}
