using PawsOff.App.Backend;
using PawsOff.Core;

namespace PawsOff.App.ViewModels;

/// <summary>На чём остановился разговор о переезде.</summary>
public enum MoveStep
{
    /// <summary>Новая папка закрыта, осталось спросить.</summary>
    Ask,
    /// <summary>Программа запущена, папка ещё открыта.</summary>
    Open,
    Restart, Stuck, Self,
    /// <summary>Перезапустили, папка закрыта.</summary>
    Done,
    Fail,
}

/// <summary>Алерт «программа сменила папку с данными». Про окно ничего не знает.</summary>
/// <param name="keep">Сторожить на новом месте.</param>
/// <param name="askSkip">Спросить PIN и снять охрану с новой папки.</param>
public sealed class MoveViewModel(Func<string, Task<GuardActionResult>> keep, Action<IReadOnlyList<SkipItem>> askSkip, IProgramRestart restart) : ViewModelBase
{
    // Отложил: спросим снова, когда окно запустится заново. До этого вопрос ждёт в «Программах».
    private readonly HashSet<string> _later = [];
    private Dictionary<string, string> _names = [];
    private IReadOnlyList<ProgramCard> _cards = [];
    private readonly Dictionary<string, ProtectedProgramState> _states = [];
    private ProgramCard? _card;
    private string _message = "";

    /// <summary>Сколько ждать, пока служба закроет папку после выхода программы.</summary>
    public TimeSpan CloseTimeout { get; init; } = TimeSpan.FromSeconds(12);

    public MoveStep Step { get; private set; }
    public bool HasMove => _card is not null;

    public string Name => _card?.Name ?? "";
    public string Note => _message.Length > 0 ? _message : Step switch
    {
        MoveStep.Open => Loc.T("Move_NoteOpen"),
        MoveStep.Restart => Loc.T("Move_NoteRestart"),
        MoveStep.Stuck => Loc.T("Move_NoteStuck"),
        MoveStep.Self => Loc.T("Move_NoteSelf"),
        MoveStep.Fail => Loc.T("Move_NoteFail"),
        _ => Loc.T("Move_NoteLocked"),
    };

    public string WasPath => _card?.Move is { } move ? EventText.ShortFolder(move.From) : "";
    public string WasNote => Loc.T(_card?.Move?.Left == true ? "Move_WasLeft" : "Move_WasGone");
    public string NowPath => _card?.Move is { } move ? EventText.ShortFolder(move.To) : "";
    public string NowNote => IsLocked ? Loc.T("Move_NowLocked")
        // При ошибке файлы закрыты от всех, а не открыты.
        : _card is not null && _states.GetValueOrDefault(_card.Id)?.Status == ProtectionStatus.Error ? Loc.T("Page_Failed")
        : Loc.F("Move_NowOpen", _card?.Move?.Found.ToLocalTime().ToString("t", Loc.Culture) ?? "");
    public bool IsLocked => _card is not null && _states.GetValueOrDefault(_card.Id)?.Status == ProtectionStatus.Protected;

    private bool CanRestart => _card is not null && restart.Knows(_card);

    /// <summary>Две большие кнопки с пояснениями: первый вопрос.</summary>
    public bool IsPair => Step is MoveStep.Ask or MoveStep.Open;
    public string MainText => Step == MoveStep.Open && CanRestart ? Loc.F("Wiz_RestartOne", Name) : Loc.T("Move_Keep");
    public string MainNote => Step != MoveStep.Open ? Loc.F("Move_KeepNote", Name)
        : CanRestart ? Loc.T("Move_RestartNote") : Loc.F("Move_KeepOpenNote", Name);
    public string BackNote => Loc.T(Step == MoveStep.Open ? "Move_BackOpenNote" : "Move_BackNote");

    public bool HasAgain => Step == MoveStep.Stuck;
    public bool HasReady => Step == MoveStep.Done;
    public bool HasBack => Step is MoveStep.Stuck or MoveStep.Self or MoveStep.Fail;
    public bool HasButtons => HasAgain || HasReady || HasBack;
    public bool IsWorking => Step is MoveStep.Restart or MoveStep.Self;
    public bool HasLater => Step is not (MoveStep.Restart or MoveStep.Done);

    public string Hint => Step switch
    {
        MoveStep.Done => Loc.F("Move_HintDone", Name),
        MoveStep.Restart => Loc.F("Move_HintRestart", Name),
        MoveStep.Ask => Loc.T("Move_Hint"),
        MoveStep.Fail => _card is not null && _states.GetValueOrDefault(_card.Id)?.Problem is { } problem ? ProgramsViewModel.ProblemText(problem) : "",
        _ => Loc.F("Move_HintOpen", Name),
    };

    public void Load(ProgramList list)
    {
        _cards = list.Programs;
        _names = ProgramsViewModel.Names(list.Programs);
        foreach (var gone in _states.Keys.Except(list.Guarded.Select(p => p.Id)).ToArray())
            _states.Remove(gone);
        // Отдельным сообщением могло прийти более новое.
        foreach (var program in list.Guarded)
            _states.TryAdd(program.Id, program);
        Pick();
    }

    public void UpdateProgram(ProtectedProgramState state)
    {
        _states[state.Id] = state;
        if (state.Id == _card?.Id)
            Settle();
    }

    /// <summary>Связь пропала: что с папкой, мы больше не знаем.</summary>
    public void Forget()
    {
        _cards = [];
        _states.Clear();
        Pick();
    }

    private void Pick()
    {
        var before = _card?.Id;
        _card = _cards.FirstOrDefault(c => c.Id == before && c.Move is not null)
            ?? _cards.FirstOrDefault(c => c.Move is not null && !_later.Contains(c.Id));
        if (_card?.Id != before)
            (Step, _message) = (MoveStep.Ask, "");
        Settle();
    }

    private void Settle()
    {
        if (_card is not null && Step is not (MoveStep.Restart or MoveStep.Done))
        {
            Step = _states.GetValueOrDefault(_card.Id) switch
            {
                { Status: ProtectionStatus.Protected } => MoveStep.Ask,
                { Problem: GuardProblem.Running } => Step is MoveStep.Stuck or MoveStep.Self ? Step : MoveStep.Open,
                { Problem: not null } => MoveStep.Fail,
                _ => Step,
            };
        }

        Raise();
    }

    /// <summary>Главная кнопка: согласиться, а если папка ещё открыта, сначала перезапустить программу.</summary>
    public Task MainAsync() => Step == MoveStep.Open && CanRestart ? RestartAsync() : KeepAsync();

    public async Task KeepAsync()
    {
        if (_card is not { } card)
            return;
        var result = await keep(card.Id);
        if (_card?.Id != card.Id)
            return;
        if (!result.Success)
        {
            _message = ProgramsViewModel.ProblemText(result.Error);
            Raise();
            return;
        }

        // Новый список уже пришёл или вот-вот придёт, а человек ответил: ждать его незачем.
        _cards = [.. _cards.Select(c => c.Id == card.Id ? c with { Move = null } : c)];
        Pick();
    }

    public async Task RestartAsync()
    {
        if (_card is not { } card || Step is not (MoveStep.Open or MoveStep.Stuck))
            return;
        Step = MoveStep.Restart;
        Raise();
        if (await restart.QuitAsync(card) is not { } again)
        {
            // Мог выйти в последний миг: тогда служба уже всё закрыла.
            Step = MoveStep.Stuck;
            Settle();
            return;
        }

        for (var left = CloseTimeout; left > TimeSpan.Zero && _states.GetValueOrDefault(card.Id) is null or { Status: ProtectionStatus.Off }; left -= TimeSpan.FromMilliseconds(100))
            await Task.Delay(100);
        // Мы её выключили, нам и включать, даже если папка не закрылась.
        again();
        if (_card?.Id != card.Id)
            return;
        Step = IsLocked ? MoveStep.Done : MoveStep.Stuck;
        Settle();
    }

    public void SelfClose()
    {
        Step = MoveStep.Self;
        Settle();
    }

    public void PutBack()
    {
        if (_card is not null)
            askSkip([new(_card.Id, _names.GetValueOrDefault(_card.Id, _card.Name))]);
    }

    public void Later()
    {
        if (_card is null || !HasLater)
            return;
        _later.Add(_card.Id);
        _card = null;
        Pick();
    }
}
