namespace PawsOff.Core;

public sealed record GuardActionResult(bool Success, string? Error = null)
{
    public static readonly GuardActionResult Ok = new(true);
}

/// <summary>
/// Настоящая охрана (WinFsp, подписи, заморозка). Отказ в доступе она выдаёт сама и не ждёт службу.
/// События могут приходить из любого потока.
/// </summary>
public interface IGuard : IDisposable
{
    event Action<DenialAttempt>? Denied;
    event Action<ProcessKey>? ProcessExited;
    event Action<ProtectedProgramState>? ProgramChanged;
    event Action<DecoyInfo>? DecoysChanged { add { } remove { } }

    DecoyInfo Decoys => DecoyInfo.None;

    /// <summary>Поставить или убрать приманки. Убирать только после верного PIN.</summary>
    GuardActionResult SetDecoys(bool on) => new(false, GuardProblem.Unknown);

    IReadOnlyList<ProtectedProgramState> Programs { get; }

    GuardSettings Settings { get; }

    void Start();

    /// <summary>
    /// Взять программу под охрану на ходу. Успех значит «принял и запомнил»: если программа открыта, папка
    /// закроется позже, об этом скажет <see cref="ProgramChanged"/>.
    /// </summary>
    GuardActionResult Add(GuardRequest request);

    /// <summary>Перестать сторожить и вернуть папку на место. Вызывать только после верного PIN.</summary>
    GuardActionResult Remove(string id);

    /// <summary>То же для нескольких сразу: человек отмечает их одним списком и вводит PIN один раз.</summary>
    GuardActionResult RemoveAll(IReadOnlyList<string> ids) =>
        ids.Select(Remove).ToArray().FirstOrDefault(r => !r.Success) ?? GuardActionResult.Ok;

    /// <summary>Признать плагины своими. Вызывать только после верного PIN; программу после этого надо открыть заново.</summary>
    /// <param name="hashes">Из <see cref="ProtectedProgramState.NewPlugins"/>, которые человек видел.</param>
    GuardActionResult Trust(string id, IReadOnlyCollection<string> hashes) => new(false, GuardProblem.Unknown);

    /// <summary>
    /// Стереть всё в папке программы, на смену которой пришла другая (<see cref="Catalog.CatalogEntry.Successor"/>). Вызывать только
    /// после верного PIN. Откажет, если у новой программы нет своего входа: тогда здесь лежит единственный.
    /// </summary>
    GuardActionResult Clear(string id) => new(false, GuardProblem.Unknown);

    /// <summary>
    /// На паузе данные открыты всем, программы работают как без охраны. Вызывать только после верного PIN.
    /// </summary>
    /// <returns>false, если не вышло.</returns>
    bool SetPaused(bool paused);

    /// <summary>
    /// Выполнить решение пользователя над замороженным процессом. Перед любым действием реализация
    /// обязана сверить время запуска из <paramref name="process"/>: номер мог достаться другому.
    /// Решения, открывающего доступ к данным, здесь нет.
    /// </summary>
    Task<GuardActionResult> ApplyAsync(ProcessKey process, UserDecision decision, CancellationToken ct = default);
}

/// <summary>Охрана не подключена: служба работает, но ничего не защищает и честно это сообщает.</summary>
public sealed class NullGuard : IGuard
{
    public event Action<DenialAttempt>? Denied { add { } remove { } }
    public event Action<ProcessKey>? ProcessExited { add { } remove { } }
    public event Action<ProtectedProgramState>? ProgramChanged { add { } remove { } }

    public IReadOnlyList<ProtectedProgramState> Programs => [];
    public GuardSettings Settings { get; } = new();

    public void Start() { }
    public bool SetPaused(bool paused) => false;
    public GuardActionResult Add(GuardRequest request) => new(false, GuardProblem.Unknown);
    public GuardActionResult Remove(string id) => new(false, GuardProblem.Unknown);

    public Task<GuardActionResult> ApplyAsync(ProcessKey process, UserDecision decision, CancellationToken ct = default) =>
        Task.FromResult(new GuardActionResult(false, "Охрана не подключена."));

    public void Dispose() { }
}
