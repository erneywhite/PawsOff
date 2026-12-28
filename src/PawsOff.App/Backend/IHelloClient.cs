using PawsOff.Core;

namespace PawsOff.App.Backend;

/// <summary>Windows Hello вместо PIN. Чтобы подтвердить так, окно передаёт <see cref="Ipc.HelloProof.Ask"/> на месте PIN.</summary>
public interface IHelloClient
{
    /// <summary>Страж принимает Hello от этого человека.</summary>
    bool HelloOn => false;
    event Action<bool>? HelloChanged { add { } remove { } }

    /// <summary>Человек подтвердил, дальше ждём не его.</summary>
    event Action? HelloSigned { add { } remove { } }

    /// <summary>Настроен ли Hello в самой Windows.</summary>
    Task<bool> CanHelloAsync() => Task.FromResult(false);
    Task<PinResult> TurnHelloOnAsync(string pin) => Task.FromResult(new PinResult(PinOutcome.Unavailable));
    Task<PinResult> TurnHelloOffAsync() => Task.FromResult(new PinResult(PinOutcome.Unavailable));

    /// <summary>Окно закрыли, пока Windows спрашивала.</summary>
    void DropHello() { }
}
