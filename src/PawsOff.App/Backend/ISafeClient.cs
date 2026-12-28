using PawsOff.Core;

namespace PawsOff.App.Backend;

/// <param name="Problem">Почему не вышло, хотя PIN верный: из <see cref="SafeProblem"/> или <see cref="GuardProblem"/>.</param>
public sealed record SafeResult(PinResult Pin, string? Problem = null)
{
    public bool Success => Pin.Outcome == PinOutcome.Ok && Problem is null;
    public static SafeResult Unavailable { get; } = new(new PinResult(PinOutcome.Unavailable));
}

/// <summary>Сейф. Говорит окно прямо со стражем: ни PIN, ни ключ службе не нужны.</summary>
public interface ISafeClient : IHelloClient
{
    /// <summary>null: связи со стражем нет, и что с сейфом, неизвестно.</summary>
    event Action<SafeInfo?>? Changed;
    event Action<SafeKnock>? Knocked;

    /// <param name="view">Имя папки, которая появится в профиле.</param>
    /// <param name="old">В этой папке уже лежит сейф.</param>
    Task<SafeResult> CreateAsync(string pin, string key, string place, string view, bool old);
    /// <param name="minutes">null: до блокировки экрана.</param>
    Task<SafeResult> OpenAsync(string pin, int? minutes);
    Task<SafeResult> ExtendAsync(int minutes);
    Task<SafeResult> CloseAsync();
    /// <summary>Перечитать все файлы или бросить. Ход и итог приходят в <see cref="Changed"/>.</summary>
    Task<SafeResult> CheckAsync(bool on);
    Task<SafeResult> AllowAsync(string pin, string exe);
    Task<SafeResult> ForbidAsync(string exe);
    /// <summary>Перестать держать сейф: файлы остаются зашифрованными на месте.</summary>
    Task<SafeResult> ForgetAsync(string pin, string key);
    /// <summary>Стереть сейф, в котором не осталось файлов.</summary>
    Task<SafeResult> RemoveEmptyAsync();
}
