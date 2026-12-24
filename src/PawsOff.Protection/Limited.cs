using System.Collections.Concurrent;

namespace PawsOff.Protection;

/// <summary>
/// Работа с чужими файлами со сроком. Владелец файла может задержать его открытие сколько угодно, и Windows это
/// не прерывает: ждём в отдельном потоке, а не дождались, идём дальше без ответа.
/// </summary>
internal static class Limited
{
    // Не дождались один раз: пока тот поток стоит, второй за ним не посылаем.
    private static readonly ConcurrentDictionary<string, byte> Stuck = new(StringComparer.OrdinalIgnoreCase);
    private const int MostStrangers = 200;
    private static int _strangers;

    /// <summary>Чужие заняли все потоки, что мы на них отвели: новых не разглядываем.</summary>
    public static bool IsFull => Volatile.Read(ref _strangers) >= MostStrangers;

    /// <param name="key">Что читаем: по нему узнаём застрявшее.</param>
    /// <param name="stranger">Ради чужой программы. Их может быть сколько угодно, поэтому на них есть предел.</param>
    /// <returns>false, если за срок не управились.</returns>
    public static bool Run<T>(string key, TimeSpan limit, Func<T> act, out T? result, bool stranger = true)
    {
        result = default;
        if (Stuck.ContainsKey(key))
            return false;
        if (stranger && Interlocked.Increment(ref _strangers) > MostStrangers)
        {
            Interlocked.Decrement(ref _strangers);
            return false;
        }

        var work = Task.Factory.StartNew(() =>
        {
            try
            {
                return act();
            }
            finally
            {
                if (stranger)
                    Interlocked.Decrement(ref _strangers);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        if (((IAsyncResult)work).AsyncWaitHandle.WaitOne(limit))
        {
            result = work.GetAwaiter().GetResult();
            return true;
        }

        Stuck[key] = 0;
        // Продолжение сработает и для той, что закончилась только что.
        _ = work.ContinueWith(t =>
        {
            _ = t.Exception;
            Stuck.TryRemove(key, out _);
        }, TaskScheduler.Default);
        return false;
    }
}
