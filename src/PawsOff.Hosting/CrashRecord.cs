using System.Runtime.InteropServices;

namespace PawsOff.Hosting;

/// <summary>
/// Упала программа или её убили: о падении Windows пишет в журнал «Приложение» ещё до конца процесса,
/// а убийство следа там не оставляет. По коду выхода не судим, его выбирает тот, кто убивает.
/// </summary>
public static class CrashRecord
{
    public static bool Exists(string exe, DateTimeOffset since)
    {
        const uint channel = 1;
        var name = Path.GetFileName(exe);
        var query = $"*[System[Provider[@Name='Application Error'] and (EventID=1000) and TimeCreated[@SystemTime>='{since.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffZ}']] and EventData[Data='{name}']]";
        var results = EvtQuery(IntPtr.Zero, "Application", query, channel);
        if (results == IntPtr.Zero)
            return false;
        try
        {
            var events = new IntPtr[1];
            if (!EvtNext(results, 1, events, 1000, 0, out var got) || got == 0)
                return false;
            EvtClose(events[0]);
            return true;
        }
        finally
        {
            EvtClose(results);
        }
    }

    [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr EvtQuery(IntPtr session, string path, string query, uint flags);

    [DllImport("wevtapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EvtNext(IntPtr results, uint size, [Out] IntPtr[] events, uint timeout, uint flags, out uint returned);

    [DllImport("wevtapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EvtClose(IntPtr handle);
}
