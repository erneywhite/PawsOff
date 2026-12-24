namespace PawsOff.Protection;

/// <summary>
/// Работа с чужими файлами со сроком. Владелец файла может задержать его открытие сколько угодно, и Windows это
/// не прерывает: ждём в отдельном потоке, а не дождались, идём дальше без ответа.
/// </summary>
internal static class Limited
{
    /// <returns>false, если за срок не управились.</returns>
    public static bool Run<T>(TimeSpan limit, Func<T> act, out T? result)
    {
        var work = Task.Factory.StartNew(act, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        if (((IAsyncResult)work).AsyncWaitHandle.WaitOne(limit))
        {
            result = work.GetAwaiter().GetResult();
            return true;
        }

        _ = work.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        result = default;
        return false;
    }
}
