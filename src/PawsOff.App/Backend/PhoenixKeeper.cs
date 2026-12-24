using PawsOff.Core;

namespace PawsOff.App.Backend;

/// <summary>Пока Phoenix под охраной, следит за его параметром запуска; сняли охрану, убирает параметр.</summary>
/// <param name="ask">Объяснить человеку, что поменяю, и получить согласие. До ответа ничего не трогаем.</param>
/// <param name="tell">Phoenix запустили без параметра.</param>
public sealed class PhoenixKeeper(PhoenixStart start, Func<IReadOnlyList<LaunchLine>, bool> ask, Action tell)
{
    private readonly SemaphoreSlim _gate = new(1);
    private readonly HashSet<int> _told = [];
    private ProtectionStatus? _status;
    private bool _wasGuarded;

    /// <summary>Вторая копия с ссылкой живёт секунду и параметра не имеет: ждём, пока уйдёт.</summary>
    public TimeSpan Settle { get; init; } = TimeSpan.FromSeconds(3);

    public async Task<GuardActionResult> GuardAsync(string id, Func<string, Task<GuardActionResult>> guard)
    {
        if (id != PhoenixStart.Id)
            return await guard(id);
        var lines = await Task.Run(start.Lines);
        if (!ask(lines))
            return new(false, GuardProblem.Declined);
        await Task.Run(start.AddKey);
        var result = await guard(id);
        if (!result.Success)
            await Task.Run(start.RemoveKey);
        return result;
    }

    public Task Load(ProgramList list)
    {
        _status = list.Guarded.FirstOrDefault(p => p.Id == PhoenixStart.Id)?.Status;
        return CheckAsync();
    }

    public Task Update(ProtectedProgramState state)
    {
        if (state.Id != PhoenixStart.Id)
            return Task.CompletedTask;
        _status = state.Status;
        return CheckAsync();
    }

    public async Task CheckAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_status is null)
            {
                if (_wasGuarded)
                    await Task.Run(start.RemoveKey);
                _wasGuarded = false;
                return;
            }

            _wasGuarded = true;
            await Task.Run(start.AddKey);
            // Пока папка не закрыта, о ней и так сказано.
            if (_status != ProtectionStatus.Protected)
                return;
            var processes = await Task.Run(start.Processes);
            if (processes.Count == 0)
            {
                await Task.Run(start.ForgetOldLogins);
                return;
            }

            if (processes.All(p => p.Value || _told.Contains(p.Key)))
                return;
            await Task.Delay(Settle);
            var plain = (await Task.Run(start.Processes)).Where(p => !p.Value && processes.ContainsKey(p.Key) && _told.Add(p.Key)).ToArray();
            if (plain.Length > 0 && _status == ProtectionStatus.Protected)
                tell();
        }
        finally
        {
            _gate.Release();
        }
    }
}
