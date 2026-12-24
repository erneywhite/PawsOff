namespace PawsOff.Core;

/// <summary>
/// Работа в чужом потоке: таймер, пул. Необработанная ошибка там роняет весь процесс, а падение стража
/// забирает с собой тома и программы под охраной.
/// </summary>
public static class Background
{
    public static void Start(Action action, Action<string> log) => ThreadPool.QueueUserWorkItem(_ => Run(action, log));

    public static void Run(Action action, Action<string> log)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            log("ошибка в фоне: " + ex);
        }
    }
}
