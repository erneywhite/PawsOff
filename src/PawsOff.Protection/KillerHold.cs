using Microsoft.Win32.SafeHandles;
using PawsOff.Core;

namespace PawsOff.Protection;

/// <param name="Before">В этот момент процесс уже работал: если он моложе, номер достался другому.</param>
public readonly record struct Suspect(int Pid, DateTime Before);

/// <summary>
/// Тот, кто завершил охрану. Служба приостанавливает его сразу, не дожидаясь нового стража, а потом
/// передаёт стражу: дальше решает человек. Windows считает приостановки, поэтому между ними процесс не оживёт.
/// </summary>
public sealed class KillerHold : IDisposable
{
    private readonly List<(int Pid, SafeProcessHandle Handle)> _frozen;

    private KillerHold(ProcessKey key, string path, List<(int, SafeProcessHandle)> frozen) => (Key, Path, _frozen) = (key, path, frozen);

    public ProcessKey Key { get; }
    public string Path { get; }

    /// <summary>
    /// Первый в цепочке, у кого нет подписи. Завершить охрану могли и чужими руками, через taskkill или
    /// PowerShell: они подписаны, поэтому смотрим, кто их запустил.
    /// </summary>
    /// <param name="chain">Сам убийца, за ним его родители.</param>
    /// <param name="ours">Наши exe: пока они без подписи, себя не трогаем.</param>
    public static KillerHold? Take(IReadOnlyList<Suspect> chain, IReadOnlyList<string> ours)
    {
        foreach (var (pid, before) in chain)
        {
            // Пока описатель открыт, номер процесса не достанется другому.
            using var process = Processes.Open(pid, Native.ProcessQueryLimited);
            if (process.IsInvalid || Processes.StartTime(process) is not { } start || DateTime.FromFileTimeUtc(start) > before
                || Processes.ImagePath(process) is not { } path || ours.Contains(path, StringComparer.OrdinalIgnoreCase)
                || Signatures.Publisher(path) is not null)
                continue;
            var frozen = Incidents.Freeze(pid);
            return frozen.Count == 0 ? null : new(new(pid, DateTimeOffset.FromFileTime(start)), path, frozen);
        }

        return null;
    }

    /// <summary>Снять свою приостановку.</summary>
    public void Dispose()
    {
        foreach (var (_, handle) in _frozen)
        {
            Native.NtResumeProcess(handle);
            handle.Dispose();
        }

        _frozen.Clear();
    }
}
