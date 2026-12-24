using System.Diagnostics;

namespace PawsOff.Service;

/// <summary>Что сейчас подключено и запущено.</summary>
/// <param name="Running">Номера процессов с именами охраняемых программ, откуда бы их ни запустили.</param>
public sealed record Surroundings(uint Drives, IReadOnlySet<int> Running);

/// <summary>
/// Когда перепроверить, там ли данные программ, которые я сторожу: раз в 15 минут, при запуске такой программы и
/// при появлении или пропаже диска. Время идёт только в <see cref="Tick"/>, поэтому всё проверяется без ожидания.
/// </summary>
/// <param name="look">Дёшево узнать, что вокруг: вызывается каждые пять секунд.</param>
/// <param name="check">Сама перепроверка, доли секунды.</param>
public sealed class Recheck(Func<Surroundings> look, Action check, Action<string>? log = null, TimeProvider? time = null) : IDisposable
{
    public static readonly TimeSpan LookEvery = TimeSpan.FromSeconds(5), CheckEvery = TimeSpan.FromMinutes(15), Settle = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private Surroundings? _before;
    private DateTimeOffset _due = DateTimeOffset.MinValue;
    private DateTimeOffset? _again;
    private ITimer? _timer;
    private int _busy;

    /// <summary>На паузе человек сам выключил охрану: брать под неё новое нельзя.</summary>
    public volatile bool Paused;

    public void Start() => _timer = _time.CreateTimer(_ => Tick(), null, LookEvery, LookEvery);

    public void Tick()
    {
        // Прошлый проход ещё идёт.
        if (Interlocked.Exchange(ref _busy, 1) == 1)
            return;
        try
        {
            if (Paused)
                return;
            var now = _time.GetUtcNow();
            var around = look();
            var started = _before is not null && around.Running.Except(_before.Running).Any();
            var moved = _before is not null && around.Drives != _before.Drives;
            _before = around;
            // Новую папку программа создаёт не в первую секунду, поэтому смотрим сразу и ещё раз чуть позже.
            if (started)
                _again = now + Settle;
            if (!started && !moved && now < _due && !(now >= _again))
                return;
            if (now >= _again)
                _again = null;
            _due = now + CheckEvery;
            check();
        }
        catch (Exception ex)
        {
            log?.Invoke("перепроверка мест не удалась: " + ex);
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }

    public static Surroundings Look(IReadOnlyList<string> exes)
    {
        var running = new HashSet<int>();
        foreach (var name in exes.Select(Path.GetFileNameWithoutExtension).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                    running.Add(process.Id);
            }
        }

        return new(Drives(), running);
    }

    private static uint Drives()
    {
        uint found = 0;
        foreach (var drive in Environment.GetLogicalDrives())
            found |= 1u << (char.ToUpperInvariant(drive[0]) - 'A');
        return found;
    }

    public void Dispose() => _timer?.Dispose();
}
