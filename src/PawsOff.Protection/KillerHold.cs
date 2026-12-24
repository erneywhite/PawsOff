using Microsoft.Win32.SafeHandles;
using PawsOff.Core;

namespace PawsOff.Protection;

/// <param name="Before">В этот момент процесс уже работал: если он моложе, номер достался другому.</param>
/// <param name="Path">Что это было, если процесс уже завершился.</param>
public readonly record struct Suspect(int Pid, DateTime Before, string? Path = null);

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

    // Чужие руки: ими охрану завершают по чьей-то просьбе. Все подписаны Microsoft.
    private static readonly HashSet<string> Hands = new(StringComparer.OrdinalIgnoreCase)
        { "taskkill.exe", "cmd.exe", "powershell.exe", "pwsh.exe", "wmic.exe", "sc.exe", "net.exe", "net1.exe",
          "wscript.exe", "cscript.exe", "mshta.exe", "rundll32.exe" };

    /// <summary>
    /// Сам убийца, если он без подписи. За taskkill или PowerShell смотрим, кто их запустил, но на первой же
    /// обычной программе останавливаемся: её лаунчер или терминал тут ни при чём.
    /// </summary>
    /// <param name="chain">Сам убийца, за ним его родители.</param>
    /// <param name="ours">Наши exe: пока они без подписи, себя не трогаем.</param>
    public static KillerHold? Take(IReadOnlyList<Suspect> chain, IReadOnlyList<string> ours)
    {
        foreach (var suspect in chain)
        {
            // Пока описатель открыт, номер процесса не достанется другому.
            using var process = Processes.Open(suspect.Pid, Native.ProcessQueryLimited);
            long? start = process.IsInvalid ? null : Processes.StartTime(process);
            // Пути нет у вышедшего: сам процесс Windows помнит, пока его описатель держит тот, кто его запустил.
            var running = start is { } time && DateTime.FromFileTimeUtc(time) <= suspect.Before ? Processes.ImagePath(process) : null;
            var alive = running is not null;
            if ((running ?? suspect.Path) is not { } path)
                return null;
            if (!Signatures.IsUnsigned(path))
            {
                if (Hands.Contains(System.IO.Path.GetFileName(path)))
                    continue;
                return null;
            }

            // Загрузчик сделал дело и вышел: смотрим, кто его запустил.
            if (!alive)
                continue;
            var frozen = Incidents.Freeze(suspect.Pid, ours);
            return frozen.Count == 0 ? null : new(new(suspect.Pid, DateTimeOffset.FromFileTime(start!.Value)), path, frozen);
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
