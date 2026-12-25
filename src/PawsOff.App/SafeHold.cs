using PawsOff.App.Backend;
using PawsOff.App.ViewModels;
using PawsOff.Core;

namespace PawsOff.App;

/// <summary>Не даёт сейфу закрыться по времени, пока идёт долгий перенос. Дальше своего предела страж без PIN не пустит.</summary>
public sealed class SafeHold(SafeViewModel safe, ISafeClient client)
{
    private const int Minutes = 15, LeftMinutes = 3;
    private bool _asking;
    private DateTimeOffset _askedAt;

    /// <summary>Звать почаще: лишнего не спросит.</summary>
    public async void Keep()
    {
        if (_asking || safe.Info is not { Status: SafeStatus.Open, Until: { } until } || until - DateTimeOffset.Now > TimeSpan.FromMinutes(LeftMinutes)
            || DateTimeOffset.Now - _askedAt < TimeSpan.FromSeconds(30))
            return;
        (_asking, _askedAt) = (true, DateTimeOffset.Now);
        await client.ExtendAsync(Minutes);
        _asking = false;
    }
}
