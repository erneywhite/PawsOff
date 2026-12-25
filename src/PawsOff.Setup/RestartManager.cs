using System.Runtime.InteropServices;
using System.Text;
using PawsOff.Ipc;

namespace PawsOff.Setup;

/// <summary>Попросить процессы выйти, как при выключении Windows. Силой не завершает.</summary>
/// <remarks>Есть среди них хоть один без окна, и Windows не попросит никого.</remarks>
public static class RestartManager
{
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct UniqueProcess
    {
        public int Pid;
        public long Started;
    }

    public static bool Shutdown(IReadOnlyList<int> pids)
    {
        var processes = pids.Select(pid => (pid, start: ProcessClock.Of(pid))).Where(p => p.start is not null)
            .Select(p => new UniqueProcess { Pid = p.pid, Started = p.start!.Value.ToFileTime() }).ToArray();
        if (RmStartSession(out var session, 0, new StringBuilder(33)) != 0)
            return false;
        try
        {
            return RmRegisterResources(session, 0, null, processes.Length, processes, 0, null) == 0 && RmShutdown(session, 0, IntPtr.Zero) == 0;
        }
        finally
        {
            _ = RmEndSession(session);
        }
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out int session, int flags, StringBuilder key);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(int session, int files, string[]? names, int count, UniqueProcess[] processes, int services, string[]? serviceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmShutdown(int session, int flags, IntPtr status);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(int session);
}
