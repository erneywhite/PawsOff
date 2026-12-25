using PawsOff.Core;

namespace PawsOff.App.Backend;

/// <summary>Сейф понарошку: PIN настоящий, папок нет.</summary>
public sealed class DemoSafe(AccessGate access) : ISafeClient
{
    private SafeInfo _info = SafeInfo.None;

    public event Action<SafeInfo?>? Changed;
    public event Action<SafeKnock>? Knocked { add { } remove { } }

    public void Start() => Changed?.Invoke(_info);

    private SafeResult Set(SafeInfo info)
    {
        _info = info;
        Changed?.Invoke(info);
        return new(new(PinOutcome.Ok));
    }

    private Task<SafeResult> WithPin(string pin, Func<SafeResult> act) => Task.Run(() =>
    {
        var result = access.Check(pin);
        return result.Outcome == PinOutcome.Ok ? act() : new SafeResult(result);
    });

    private static SafeResult No(string problem) => new(new(PinOutcome.Ok), problem);

    public Task<SafeResult> CreateAsync(string pin, string key, string place, string view, bool old) => WithPin(pin, () =>
        !access.CheckRecoveryKey(key) ? No(SafeProblem.WrongPhrase) : Set(new(SafeStatus.Closed, @"C:\Users\demo\" + view, place)));

    public Task<SafeResult> OpenAsync(string pin, int? minutes) => WithPin(pin, () =>
        Set(_info with { Status = SafeStatus.Open, Until = minutes is { } m ? DateTimeOffset.Now.AddMinutes(m) : null }));

    public Task<SafeResult> ExtendAsync(int minutes) => Task.FromResult(Set(_info with { Until = _info.Until?.AddMinutes(minutes) }));

    public Task<SafeResult> CloseAsync() => Task.FromResult(Set(_info with { Status = SafeStatus.Closed, Until = null }));

    public Task<SafeResult> AllowAsync(string pin, string exe) => WithPin(pin, () => TheftSignsReader.IsRunner(exe) ? No(SafeProblem.Runner)
        : Set(_info with { Programs = [.. _info.Programs.Where(p => p.Exe != exe), new(exe, null, null)] }));

    public Task<SafeResult> ForbidAsync(string exe) => Task.FromResult(Set(_info with { Programs = [.. _info.Programs.Where(p => p.Exe != exe)] }));

    public Task<SafeResult> ForgetAsync(string pin, string key) => WithPin(pin, () => access.CheckRecoveryKey(key) ? Set(SafeInfo.None) : No(SafeProblem.WrongPhrase));
}
