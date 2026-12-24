using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using PawsOff.Core;

namespace PawsOff.Protection;

internal sealed record Rejection(DenialReason Reason, string? Detail = null);

/// <summary>Та ли это программа: путь, образ именно этого процесса, подпись издателя, модули внутри.</summary>
internal sealed class ProgramIdentity
{
    private const int KnownLimit = 50;
    private const int ModuleCheckEveryMs = 250;

    private readonly string _exe;
    private readonly IReadOnlyList<string> _masks;
    private readonly string? _publisher;
    private readonly string? _knownFile;
    // Помним только удачные проверки: временный сбой в начале загрузки не должен запереть программу до перезапуска.
    private readonly HashSet<string> _verified = [];
    private readonly Dictionary<string, Loaded> _modules = [];
    private long _guardedSince = long.MaxValue;

    private sealed class Loaded
    {
        public readonly HashSet<string> Seen = [];
        public long CheckedAt = long.MinValue / 2;
        public string? Bad;
    }

    /// <param name="publisher">null — программа без подписи, проверяется только путь.</param>
    /// <param name="knownFile">Проверенные до перезапуска службы процессы; файл доступен только SYSTEM.</param>
    /// <param name="masks">Папки других версий, см. <see cref="ExeMask"/>. Без издателя не действуют.</param>
    public ProgramIdentity(string exe, string? publisher, string? knownFile = null, IReadOnlyList<string>? masks = null)
    {
        _masks = publisher is null ? [] : masks ?? [];
        _exe = exe;
        _publisher = publisher;
        _knownFile = knownFile;
        if (knownFile is not null && File.Exists(knownFile))
            _verified.UnionWith(File.ReadAllLines(knownFile).TakeLast(KnownLimit));
    }

    /// <summary>
    /// Программа, стартовавшая без охраны, не нашла своих данных и может записать поверх них пустые.
    /// Такую не пускаем до перезапуска.
    /// </summary>
    public void GuardedFrom(DateTimeOffset time) => Interlocked.Exchange(ref _guardedSince, time.ToFileTime());

    /// <returns>null — своя программа, иначе причина отказа.</returns>
    public Rejection? Check(int pid)
    {
        using var process = Processes.Open(pid, Native.ProcessQuery | Native.ProcessQueryLimited);
        if (process.IsInvalid || Processes.ImagePath(process) is not { } path)
        {
            // У защищённых процессов Windows путь виден только с урезанными правами.
            return new Rejection(DenialReason.OtherProgram);
        }

        if (!Processes.IsSame(path, _exe, _masks))
            return new Rejection(DenialReason.OtherProgram);
        if (Processes.StartTime(process) is not { } start)
            return new Rejection(DenialReason.OtherProgram);

        // Время запуска в ключе, чтобы чужой процесс не получил ответ по старому номеру.
        var key = pid + ":" + start;
        return CheckFile(process, path, key, start) ?? CheckModules(pid, key);
    }

    private Rejection? CheckFile(SafeProcessHandle process, string path, string key, long start)
    {
        lock (_verified)
        {
            if (_verified.Contains(key))
                return null;
        }

        if (Verify(process, path) is { } bad)
            return new Rejection(DenialReason.BadSignature, bad);
        if (start < Interlocked.Read(ref _guardedSince))
            return new Rejection(DenialReason.StartedBeforeGuard);

        lock (_verified)
        {
            if (_verified.Add(key) && _knownFile is not null)
                File.AppendAllText(_knownFile, key + Environment.NewLine);
        }

        return null;
    }

    private string? Verify(SafeProcessHandle process, string path)
    {
        // Чтение без разрешения на запись: файл не подменят, пока идёт проверка.
        using var file = Native.CreateFile(path, Native.GenericRead | Native.Execute | Native.Synchronize,
            Native.ShareRead | Native.ShareDelete, IntPtr.Zero, Native.OpenExisting, 0, IntPtr.Zero);
        if (file.IsInvalid)
            return "файл не открылся, ошибка " + Marshal.GetLastWin32Error();
        if (!RunsFrom(process, file))
            return "файл подменён после запуска";
        if (_publisher is null)
            return null;
        var code = Signatures.Embedded(file, path, out var organization);
        if (code != 0)
            return $"подпись не прошла, 0x{code:X}";
        return organization == _publisher ? null : "другой издатель: " + organization;
    }

    /// <summary>Процесс запущен именно из этого файла, а не из переименованного после старта.</summary>
    internal static bool RunsFrom(SafeProcessHandle process, SafeFileHandle file)
    {
        const int processImageFileMapping = 44;
        var value = file.DangerousGetHandle();
        return Native.NtQueryInformationProcess(process, processImageFileMapping, ref value, IntPtr.Size, IntPtr.Zero) == 0;
    }

    // Не чаще раза в 250 мс: DLL могла загрузиться уже после первой проверки, а открытий файлов бывают тысячи.
    private Rejection? CheckModules(int pid, string key)
    {
        Loaded state;
        lock (_modules)
        {
            // Записи завершившихся процессов копятся медленно, но служба живёт неделями.
            if (_modules.Count > 200)
                _modules.Clear();
            if (!_modules.TryGetValue(key, out state!))
                _modules[key] = state = new Loaded();
        }

        lock (state)
        {
            if (state.Bad is null && Environment.TickCount64 - state.CheckedAt > ModuleCheckEveryMs)
            {
                state.Bad = ModuleCheck.Find(pid, state.Seen);
                state.CheckedAt = Environment.TickCount64;
            }

            return state.Bad is null ? null : new Rejection(DenialReason.ForeignModule, state.Bad);
        }
    }
}
