namespace PawsOff.App;

/// <summary>
/// Когда спрашивать PIN: человек только что зашёл в закрытый сейф. Проводник перечитывает открытую папку и сам, и человек
/// мог уже ответить «Отмена», поэтому на каждое окно Проводника спрашиваем один раз, пока он из сейфа не выйдет.
/// </summary>
public sealed class SafeVisits
{
    private int _asked;

    /// <summary>Есть ли окна, о которых уже спрашивали: за ними надо следить.</summary>
    public bool IsWatching => _asked > 0;

    /// <param name="showing">Сколько окон Проводника показывают сейф сейчас.</param>
    /// <returns>Прибавилось окно: пора спросить.</returns>
    public bool Look(int showing)
    {
        var entered = showing > _asked;
        _asked = showing;
        return entered;
    }

    /// <summary>Сейф закрылся. Кто на него в это время смотрел, тот не заходил.</summary>
    public void Closed() => _asked = int.MaxValue;
}
