using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using PawsOff.Core;

namespace PawsOff.Service;

/// <param name="Chain">Сам убийца, за ним его родители, начиная с ближайшего.</param>
public sealed record Killing(Culprit By, IReadOnlyList<Protection.Suspect> Chain);

/// <summary>
/// Кто завершил нашу службу или окно. Пишет сама Windows (сеанс ETW), поэтому запись переживает смерть
/// службы. Сеансов два, работают по очереди: сначала начинаем новый, потом читаем старый, и завершений
/// без записи не бывает. Администратор может остановить сеанс раньше, тогда виновник останется неизвестным.
/// </summary>
public sealed class KillTrace(string file, Action<string> log, string session = "PawsOffKills") : IDisposable
{
    private static readonly Guid AuditCalls = new("e02a841c-75a3-4fa7-afc8-ae09cf9b7f23");
    private static readonly Guid ProcessStarts = new("22fb2cd6-0e7b-422b-a0c7-2fad1fd0e716");
    private const ushort Terminated = 2, Started = 1;
    private const int FileMegabytes = 4, KeptEntries = 5000, ChainLimit = 3;

    private readonly Lock _gate = new();
    // Прочитанное из прошлых файлов: завершить могли и стража, и службу подряд.
    private IReadOnlyList<Entry> _earlier = [];

    /// <summary>Событие из записи. Для запуска Target это новый процесс, Actor его родитель.</summary>
    public sealed record Entry(bool IsKill, int Target, int Actor, DateTime Time, string? Path, string? User);

    public void Start()
    {
        lock (_gate)
            Rotate();
    }

    private string FileOf(int slot) => slot == 0 ? file : Path.ChangeExtension(file, "2" + Path.GetExtension(file));
    private string SessionOf(int slot) => slot == 0 ? session : session + "2";

    private void Rotate()
    {
        var spare = IsRunning(0) ? 1 : 0;
        Collect(spare);
        if (Try(() => Begin(spare)))
        {
            Collect(1 - spare);
            return;
        }

        // Новый сеанс не начался: перезапускаем прежний.
        Collect(1 - spare);
        Try(() => Begin(1 - spare));
    }

    // Файл мог остаться и от службы, которая упала.
    private void Collect(int slot) => Try(() =>
    {
        End(slot);
        if (!File.Exists(FileOf(slot)))
            return;
        _earlier = [.. _earlier.Concat(Read(FileOf(slot))).OrderBy(e => e.Time).TakeLast(KeptEntries)];
        File.Delete(FileOf(slot));
    });

    /// <param name="since">Время запуска процесса: раньше него тот же номер мог быть у другого.</param>
    /// <returns>null, если узнать не вышло.</returns>
    public Killing? WhoKilled(int pid, DateTime since)
    {
        lock (_gate)
        {
            Rotate();
            var found = Find(_earlier, pid, since, Running);
            return found is null ? null : found with { By = found.By with { User = NameOf(found.By.User) } };
        }
    }

    public void Dispose()
    {
        lock (_gate)
            for (var slot = 0; slot < 2; slot++)
                Try(() => End(slot));
    }

    private bool Try(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException)
        {
            log("запись о завершениях процессов: " + ex.Message);
            return false;
        }
    }

    /// <summary>Номера процессов Windows раздаёт повторно, поэтому берём последний запуск перед нужным моментом.</summary>
    public static Killing? Find(IReadOnlyList<Entry> entries, int pid, DateTime since, Func<int, DateTime, (string Path, int Parent)?> running)
    {
        // Процесс, который завершился сам, числится собственным убийцей.
        if (entries.LastOrDefault(e => e.IsKill && e.Target == pid && e.Actor != pid && e.Time >= since) is not { } kill)
            return null;
        Entry? StartOf(int id, DateTime before) => entries.LastOrDefault(e => !e.IsKill && e.Target == id && e.Time <= before);

        var start = StartOf(kill.Actor, kill.Time);
        if ((start?.Path ?? running(kill.Actor, kill.Time)?.Path) is not { } path)
            return null;
        var parent = start is null ? null : StartOf(start.Actor, start.Time)?.Path ?? running(start.Actor, start.Time)?.Path;
        var chain = new List<Protection.Suspect>();
        var next = new Protection.Suspect(kill.Actor, kill.Time, path);
        while (chain.Count < ChainLimit && next.Pid > 4)
        {
            chain.Add(next);
            var (id, before) = StartOf(next.Pid, next.Before) is { } known ? (known.Actor, known.Time) : (running(next.Pid, next.Before)?.Parent ?? 0, next.Before);
            next = new(id, before, StartOf(id, before)?.Path ?? running(id, before)?.Path);
        }

        return new Killing(new Culprit(path, parent, kill.User), chain);
    }

    // Процесс, запущенный до начала записи: спрашиваем Windows, пока он жив и номер ещё его.
    private static (string, int)? Running(int pid, DateTime before)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            if (process.StartTime.ToUniversalTime() > before || Ipc.ExePathClientVerifier.TryGetImagePath(pid) is not { } path)
                return null;
            // Номер родителя мог достаться другому: настоящий родитель старше.
            var parent = Protection.Processes.Parents().GetValueOrDefault(pid);
            return (path, parent > 4 && Protection.Processes.StartedAfter(pid, parent) ? parent : 0);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    private void Begin(int slot)
    {
        var properties = Properties(FileOf(slot));
        try
        {
            Check(StartTrace(out var handle, SessionOf(slot), properties));
            Enable(handle, AuditCalls, 0, Terminated);
            Enable(handle, ProcessStarts, 0x10, Started);
        }
        finally
        {
            Marshal.FreeHGlobal(properties);
        }
    }

    private void End(int slot)
    {
        const uint stop = 1;
        const int notFound = 4201;
        var properties = Properties(null);
        try
        {
            var error = ControlTrace(0, SessionOf(slot), properties, stop);
            if (error != notFound)
                Check(error);
        }
        finally
        {
            Marshal.FreeHGlobal(properties);
        }
    }

    private bool IsRunning(int slot)
    {
        const uint query = 0;
        var properties = Properties(null);
        try
        {
            return ControlTrace(0, SessionOf(slot), properties, query) == 0;
        }
        finally
        {
            Marshal.FreeHGlobal(properties);
        }
    }

    // EVENT_TRACE_PROPERTIES, за ней место под имя сеанса и файла.
    private static IntPtr Properties(string? path)
    {
        const int size = 120, name = 1024, total = size + name * 2;
        var p = Marshal.AllocHGlobal(total);
        Marshal.Copy(new byte[total], 0, p, total);
        Marshal.WriteInt32(p, 0, total);
        Marshal.WriteInt32(p, 40, 1);
        Marshal.WriteInt32(p, 44, 0x20000);
        Marshal.WriteInt32(p, 48, 64);
        Marshal.WriteInt32(p, 60, FileMegabytes);
        Marshal.WriteInt32(p, 64, 0x2);
        Marshal.WriteInt32(p, 68, 1);
        Marshal.WriteInt32(p, 112, size + name);
        Marshal.WriteInt32(p, 116, size);
        if (path is not null)
        {
            var bytes = Encoding.Unicode.GetBytes(path + "\0");
            if (bytes.Length > name)
                throw new IOException("слишком длинный путь " + path);
            Marshal.Copy(bytes, 0, p + size + name, bytes.Length);
        }

        return p;
    }

    // Берём одно событие из десятков: остальные шли бы сотнями в секунду.
    private static void Enable(ulong handle, Guid provider, ulong keyword, ushort eventId)
    {
        var memory = Marshal.AllocHGlobal(80);
        try
        {
            Marshal.Copy(new byte[80], 0, memory, 80);
            IntPtr parameters = memory, filter = memory + 48, ids = memory + 64;
            Marshal.WriteInt32(parameters, 0, 2);
            Marshal.WriteInt32(parameters, 4, 1); // приложить SID
            Marshal.WriteIntPtr(parameters, 32, filter);
            Marshal.WriteInt32(parameters, 40, 1);
            Marshal.WriteInt64(filter, 0, ids);
            Marshal.WriteInt32(filter, 8, 6);
            Marshal.WriteInt32(filter, 12, unchecked((int)0x80000200));
            Marshal.WriteByte(ids, 0, 1);
            Marshal.WriteInt16(ids, 2, 1);
            Marshal.WriteInt16(ids, 4, (short)eventId);
            Check(EnableTraceEx2(handle, provider, 1, 5, keyword, 0, 0, parameters));
        }
        finally
        {
            Marshal.FreeHGlobal(memory);
        }
    }

    private static List<Entry> Read(string path)
    {
        var entries = new List<Entry>();
        RecordCallback callback = record =>
        {
            // Исключение не должно уйти в код Windows.
            try
            {
                if (Parse(record) is { } entry)
                    entries.Add(entry);
            }
            catch (Exception)
            {
            }
        };
        const int size = 448;
        var log = Marshal.AllocHGlobal(size);
        var name = Marshal.StringToHGlobalUni(path);
        try
        {
            Marshal.Copy(new byte[size], 0, log, size);
            Marshal.WriteIntPtr(log, 0, name);
            Marshal.WriteInt32(log, 28, 0x10000000);
            Marshal.WriteIntPtr(log, 424, Marshal.GetFunctionPointerForDelegate(callback));
            var handle = OpenTrace(log);
            if (handle == ulong.MaxValue)
                throw new Win32Exception();
            try
            {
                Check(ProcessTrace([handle], 1, IntPtr.Zero, IntPtr.Zero));
            }
            finally
            {
                _ = CloseTrace(handle);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(name);
            Marshal.FreeHGlobal(log);
            GC.KeepAlive(callback);
        }

        return [.. entries.OrderBy(e => e.Time)];
    }

    private static Entry? Parse(IntPtr record)
    {
        var provider = Marshal.PtrToStructure<Guid>(record + 24);
        var id = (ushort)Marshal.ReadInt16(record, 40);
        var time = DateTime.FromFileTimeUtc(Marshal.ReadInt64(record, 16));
        if (provider == AuditCalls && id == Terminated)
        {
            return Number(record, "ReturnCode") == 0
                ? new(true, Number(record, "TargetProcessId"), Marshal.ReadInt32(record, 12), time, null, UserOf(record))
                : null;
        }

        return provider == ProcessStarts && id == Started
            ? // Кто создал процесс на самом деле. ParentProcessID назначает создатель, и так подставляют невиновного.
              new(false, Number(record, "ProcessID"), Marshal.ReadInt32(record, 12), time,
                DosPath(Encoding.Unicode.GetString(Property(record, "ImageName")).TrimEnd('\0')), null)
            : null;
    }

    private static int Number(IntPtr record, string name) => BitConverter.ToInt32(Property(record, name));

    private static byte[] Property(IntPtr record, string name)
    {
        var text = Marshal.StringToHGlobalUni(name);
        try
        {
            var wanted = new PropertyDescriptor { Name = text, Index = uint.MaxValue };
            Check(TdhGetPropertySize(record, 0, IntPtr.Zero, 1, ref wanted, out var size));
            var value = new byte[size];
            Check(TdhGetProperty(record, 0, IntPtr.Zero, 1, ref wanted, size, value));
            return value;
        }
        finally
        {
            Marshal.FreeHGlobal(text);
        }
    }

    private static string? UserOf(IntPtr record)
    {
        const int sidType = 2;
        var items = Marshal.ReadIntPtr(record, 88);
        for (var i = 0; i < (ushort)Marshal.ReadInt16(record, 84); i++)
        {
            var item = items + i * 16;
            if (Marshal.ReadInt16(item, 2) != sidType)
                continue;
            return new SecurityIdentifier(Marshal.ReadIntPtr(item, 8)).Value;
        }

        return null;
    }

    // Имя спрашиваем только для найденного: на каждое событие это долго.
    private static string? NameOf(string? sid)
    {
        try
        {
            return sid is null ? null : new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value.Split('\\')[^1];
        }
        catch (SystemException)
        {
            return sid;
        }
    }

    private static string DosPath(string path)
    {
        foreach (var drive in DriveInfo.GetDrives())
        {
            var letter = drive.Name[..2];
            var target = new char[512];
            if (QueryDosDevice(letter, target, target.Length) == 0)
                continue;
            var device = new string(target, 0, Array.IndexOf(target, '\0')) + "\\";
            if (path.StartsWith(device, StringComparison.OrdinalIgnoreCase))
                return letter + "\\" + path[device.Length..];
        }

        return path;
    }

    private static void Check(int error)
    {
        if (error != 0)
            throw new Win32Exception(error);
    }

    private delegate void RecordCallback(IntPtr record);

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyDescriptor
    {
        public long Name;
        public uint Index;
        public uint Reserved;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "StartTraceW")]
    private static extern int StartTrace(out ulong handle, string name, IntPtr properties);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "ControlTraceW")]
    private static extern int ControlTrace(ulong handle, string name, IntPtr properties, uint control);

    [DllImport("advapi32.dll")]
    private static extern int EnableTraceEx2(
        ulong handle, in Guid provider, uint control, byte level, ulong matchAny, ulong matchAll, uint timeout, IntPtr parameters);

    [DllImport("advapi32.dll", EntryPoint = "OpenTraceW", SetLastError = true)]
    private static extern ulong OpenTrace(IntPtr log);

    [DllImport("advapi32.dll")]
    private static extern int ProcessTrace(ulong[] handles, uint count, IntPtr from, IntPtr to);

    [DllImport("advapi32.dll")]
    private static extern int CloseTrace(ulong handle);

    [DllImport("tdh.dll")]
    private static extern int TdhGetPropertySize(
        IntPtr record, uint contexts, IntPtr context, uint count, ref PropertyDescriptor property, out uint size);

    [DllImport("tdh.dll")]
    private static extern int TdhGetProperty(
        IntPtr record, uint contexts, IntPtr context, uint count, ref PropertyDescriptor property, uint size, byte[] value);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "QueryDosDeviceW")]
    private static extern int QueryDosDevice(string device, char[] target, int size);
}
