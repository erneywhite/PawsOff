namespace PawsOff.Setup;

/// <summary>Чем занята установка. У обновления те же части, но в них другие дела. Порядок как у частей лапы в окне: ладонь, потом пальцы слева направо.</summary>
public enum SetupPart { Files, CheckDriver, Driver, Guard, Service, Open }

/// <summary>Чем кончился шаг, который не обязан был удаться.</summary>
public enum SetupProblem { Other, NoSpace, Busy, Driver, FileInUse, Service, ProgramOpen, SafeOpen, FolderKept }

/// <summary>Шаг не вышел, и мы знаем почему.</summary>
public sealed class SetupException(SetupProblem problem, string message, int code = 0) : Exception(message)
{
    public SetupProblem Problem { get; } = problem;
    public int Code { get; } = code;
}

public enum SetupEnd { Done, Reboot, Cancelled, Failed }

/// <param name="Part">На чём остановились.</param>
/// <param name="Clean">Всё сделанное отменено.</param>
public sealed record SetupResult(SetupEnd End, SetupPart Part, SetupProblem Problem = SetupProblem.Other, string Detail = "", int Code = 0, bool Clean = true, bool WindowIsLate = false);

public sealed class SetupContext(Action<double> progress, Action<string> log, CancellationToken stop)
{
    private readonly Stack<(string Name, Action Undo)> _undo = [];

    public CancellationToken Stop { get; } = stop;
    public bool NeedsReboot { get; set; }

    /// <summary>Программа работает, но окна мы не дождались.</summary>
    public bool WindowIsLate { get; set; }

    /// <summary>Доля нынешнего шага, от 0 до 1.</summary>
    public void Progress(double share) => progress(share);

    public void Log(string text) => log(text);

    /// <summary>Что сделать, если дальше не выйдет. Записывать до самого действия: оно могло успеть наполовину.</summary>
    public void OnFail(string name, Action undo) => _undo.Push((name, undo));

    /// <summary>Назад дороги нет: сделанное до этого уже не отменяем.</summary>
    public void Commit() => _undo.Clear();

    internal bool RollBack()
    {
        var clean = true;
        while (_undo.TryPop(out var step))
        {
            try
            {
                step.Undo();
                log("отменено: " + step.Name);
            }
            catch (Exception ex)
            {
                // Остальное всё равно отменяем.
                clean = false;
                log($"не отменилось: {step.Name}: {ex.Message}");
            }
        }

        return clean;
    }
}

public sealed record SetupStep(SetupPart Part, Action<SetupContext> Do);

/// <summary>Выполняет шаги по порядку, а если один не вышел, отменяет сделанное с конца.</summary>
public sealed class StepRunner(IReadOnlyList<SetupStep> steps, Action<SetupPart, double> progress, Action<string> log, SetupPart lastCancel = StepRunner.LastCancel)
{
    /// <summary>С этого шага отмены уже нет: службы работают, проще удалить программу целиком.</summary>
    public const SetupPart LastCancel = SetupPart.Driver;

    public SetupResult Run(CancellationToken stop)
    {
        var part = steps[0].Part;
        var context = new SetupContext(share => progress(part, share), log, stop);
        try
        {
            foreach (var step in steps)
            {
                part = step.Part;
                if (part <= lastCancel + 1)
                    stop.ThrowIfCancellationRequested();
                log("шаг: " + part);
                progress(part, 0);
                step.Do(context);
                progress(part, 1);
            }

            log(context.NeedsReboot ? "готово, нужна перезагрузка" : "готово");
            return new(context.NeedsReboot ? SetupEnd.Reboot : SetupEnd.Done, part, WindowIsLate: context.WindowIsLate);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            log("отмена по просьбе человека");
            return new(SetupEnd.Cancelled, part, Clean: context.RollBack());
        }
        catch (Exception ex)
        {
            log($"не вышло: {part}: {ex}");
            var known = ex as SetupException;
            var problem = known?.Problem ?? (ex.HResult & 0xFFFF) switch
            {
                0x70 or 0x27 when ex is IOException => SetupProblem.NoSpace,
                0x20 or 0x21 when ex is IOException => SetupProblem.FileInUse,
                _ => SetupProblem.Other,
            };
            return new(SetupEnd.Failed, part, problem, ex.Message, known?.Code ?? 0, context.RollBack());
        }
    }
}
