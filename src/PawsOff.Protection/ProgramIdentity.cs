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
    private readonly string? _require;
    // Помним только удачные проверки: временный сбой в начале загрузки не должен запереть программу до перезапуска.
    private readonly HashSet<string> _verified = [];
    private readonly Dictionary<string, Loaded> _modules = [];
    private long _guardedSince = long.MaxValue;

    /// <summary>Каким плагинам верим. Меняется, когда человек признаёт новый.</summary>
    public volatile Plugins Plugins = new([], []);

    /// <summary>Параметры запуска, с которыми не пускаем, см. <see cref="LaunchRule"/>.</summary>
    public IReadOnlyList<string> Forbid { get; init; } = [];
    public IReadOnlyList<string> ForbidEnv { get; init; } = [];

    /// <summary>См. <see cref="PawsOff.Core.Catalog.CatalogEntry.Inner"/>.</summary>
    public string? Inner { get; init; }

    /// <summary>Чьи это файлы. Та же программа другого пользователя к ним не попадёт.</summary>
    public string? User { get; init; }

    /// <summary>См. <see cref="VaultConfig.Product"/>.</summary>
    public string? Product { get; init; }

    /// <summary>Из папок пользователя годятся модули только этого издателя и Microsoft; null, если любого.</summary>
    public string? OnlyFrom { get; init; }

    /// <summary>Закрыть папки плагинов, пока программа открыта. Возвращает путь, если поручиться за них нельзя.</summary>
    public Func<string?>? HoldPlugins { get; init; }

    /// <summary>Тот ли у программы код: путь exe и время запуска. Возвращает то, из-за чего не пускаем.</summary>
    public Func<string, DateTime, KnownModule?>? CheckCode { get; init; }

    /// <summary>Программу запустили с незнакомыми плагинами, и к файлам её не пустили; пусто, если теперь всё в порядке.</summary>
    public event Action<IReadOnlyList<KnownModule>>? PluginsChecked;

    private sealed class Loaded
    {
        public readonly HashSet<string> Seen = [];
        public long CheckedAt = long.MinValue / 2;
        public string? Bad;
        public bool IsCode;
    }

    /// <param name="publisher">null — программа без подписи, проверяется только путь.</param>
    /// <param name="knownFile">Проверенные до перезапуска службы процессы; файл доступен только SYSTEM.</param>
    /// <param name="require">Обязательный параметр запуска, см. <see cref="LaunchRule"/>.</param>
    /// <param name="masks">Папки других версий, см. <see cref="ExeMask"/>. Без издателя не действуют.</param>
    public ProgramIdentity(string exe, string? publisher, string? knownFile = null, IReadOnlyList<string>? masks = null, string? require = null)
    {
        _require = require;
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

    /// <summary>Свои процессы, которые открыты дольше, чем стоит нынешний том.</summary>
    public IReadOnlyList<string> Survivors()
    {
        var since = Interlocked.Read(ref _guardedSince);
        string[] keys;
        lock (_verified)
            keys = [.. _verified];
        return [.. keys.Where(k => StartOf(k) < since && IsAlive(k))];
    }

    internal static bool IsAlive(string key) => PathOf(key) is not null;

    /// <summary>Откуда запущен этот процесс; null, если он уже вышел.</summary>
    internal static string? PathOf(string key)
    {
        if (!int.TryParse(key.AsSpan(0, Math.Max(0, key.IndexOf(':'))), out var pid))
            return null;
        using var process = Processes.Open(pid, Native.ProcessQueryLimited);
        // У вышедшего, чей описатель ещё кто-то держит, время запуска есть, а пути уже нет.
        return !process.IsInvalid && Processes.StartTime(process) == StartOf(key) ? Processes.ImagePath(process) : null;
    }

    private static long StartOf(string key) => long.TryParse(key.AsSpan(key.IndexOf(':') + 1), out var start) ? start : long.MaxValue;

    /// <returns>null — своя программа, иначе причина отказа.</returns>
    public Rejection? Check(int pid)
    {
        using var process = Processes.Open(pid, Native.ProcessQuery | Native.ProcessQueryLimited | (ForbidEnv.Count > 0 ? Native.ProcessVmRead : 0));
        if (process.IsInvalid || Processes.ImagePath(process) is not { } path)
        {
            // У защищённых процессов Windows путь виден только с урезанными правами.
            return new Rejection(DenialReason.OtherProgram);
        }

        if (Processes.StartTime(process) is not { } start)
            return new Rejection(DenialReason.OtherProgram);

        // Время запуска в ключе, чтобы чужой процесс не получил ответ по старому номеру.
        var key = pid + ":" + start;
        // Steam, обновляясь, переименовывает собственный exe на ходу. Процесс от этого другим не становится.
        if (!Processes.IsSame(path, _exe, _masks) && !IsVerified(key))
            return new Rejection(DenialReason.OtherProgram);
        return Refused(key) ?? CheckFile(process, path, key, start) ?? CheckModules(pid, key);
    }

    // Отказ из-за модуля до перезапуска программы не меняется, и проверять всё заново на каждый файл незачем.
    private Rejection? Refused(string key)
    {
        lock (_modules)
            return _modules.TryGetValue(key, out var state) && state.Bad is { } bad ? new(state.IsCode ? DenialReason.AlteredCode : DenialReason.ForeignModule, bad) : null;
    }

    /// <summary>С запасом на медленный диск и антивирус сразу после включения компьютера.</summary>
    internal static readonly TimeSpan FileLimit = TimeSpan.FromSeconds(30);

    private bool IsVerified(string key)
    {
        lock (_verified)
            return _verified.Contains(key);
    }

    private Rejection? CheckFile(SafeProcessHandle process, string path, string key, long start)
    {
        if (IsVerified(key))
            return null;

        // Мы внутри запроса к тому: держать его открытием файла никто не должен.
        if ((Limited.Run("exe " + path, FileLimit, () => Verify(process, path), out var bad, stranger: false) ? bad : "файл программы не открывается") is not null)
            return new Rejection(DenialReason.BadSignature, bad ?? "файл программы не открывается");
        if (start < Interlocked.Read(ref _guardedSince))
            return new Rejection(DenialReason.StartedBeforeGuard);
        if (User is not null && Processes.UserOf(process) is var user && user != User)
            return new Rejection(DenialReason.OtherProgram, user ?? "владелец процесса неизвестен");
        if (_require is not null && !LaunchRule.Holds(WindowsSources.CommandLine(process), _require))
            return new Rejection(DenialReason.WrongStart, _require);
        // Раньше запрещённых параметров: VS Code сам запускает расширения с «--inspect-port», и человек искал бы его зря.
        if (Inner is not null && LaunchRule.Forbidden(WindowsSources.CommandLine(process), [Inner]) is not null)
            return new Rejection(DenialReason.InnerProcess);
        if (Forbid.Count > 0 && LaunchRule.Forbidden(WindowsSources.CommandLine(process), Forbid) is { } risky)
            return new Rejection(DenialReason.RiskyStart, risky);
        if (ForbidEnv.Count > 0 && LaunchRule.ForbiddenVariable(ReadEnvironment(process), ForbidEnv) is { } variable)
            return new Rejection(DenialReason.RiskyStart, variable);

        if (CheckCode is not null && string.Equals(Path.GetFileName(path), Path.GetFileName(_exe), StringComparison.OrdinalIgnoreCase))
        {
            // Дочерний процесс делает то, что велит главный, а запустить его можно и после того, как файлы вернули на место.
            if (FamilyStart(process, path, start) is not { } family)
                return new Rejection(DenialReason.InnerProcess);
            var altered = Limited.Run("code " + path, FileLimit, () => CheckCode(path, DateTime.FromFileTimeUtc(family)), out var found, stranger: false) ? found : new KnownModule(path, "");
            PluginsChecked?.Invoke(altered is null ? [] : [altered]);
            if (altered is not null)
            {
                // До перезапуска: чужой код уже выполняется, даже если файлы вернули на место.
                lock (_modules)
                    _modules[key] = new Loaded { Bad = altered.Path, IsCode = true };
                return new Rejection(DenialReason.AlteredCode, altered.Path);
            }
        }

        // До первого же файла: плагин загрузится позже, но вытащит прочитанное прямо из памяти программы.
        // Помощники плагинов не грузят.
        if (string.Equals(path, _exe, StringComparison.OrdinalIgnoreCase))
        {
            // Сначала закрыть, потом смотреть: между проверкой и загрузкой ничего не должно появиться.
            var unknown = HoldPlugins?.Invoke() is { } open ? [new KnownModule(open, "")] : Plugins.Unknown();
            PluginsChecked?.Invoke(unknown);
            if (unknown.Count > 0)
            {
                // До перезапуска: плагин уже внутри, даже если его файл потом признают или уберут.
                lock (_modules)
                    _modules[key] = new Loaded { Bad = unknown[0].Path };
                return new Rejection(DenialReason.ForeignModule, unknown[0].Path);
            }
        }

        lock (_verified)
        {
            if (_verified.Add(key) && _knownFile is not null)
                File.AppendAllText(_knownFile, key + Environment.NewLine);
        }

        return null;
    }

    /// <returns>Когда запустили самый первый процесс этой программы над нашим; null, если наш дочерний, а главного уже нет.</returns>
    internal static long? FamilyStart(SafeProcessHandle process, string path, long start)
    {
        var parents = Processes.Parents();
        var (pid, found) = (Native.GetProcessId(process), false);
        // Номер мог достаться другому, поэтому родитель обязан быть старше.
        for (var i = 0; i < 16 && parents.TryGetValue(pid, out var parent); i++)
        {
            using var above = Processes.Open(parent, Native.ProcessQueryLimited);
            if (above.IsInvalid || Processes.ImagePath(above) is not { } image || !image.Equals(path, StringComparison.OrdinalIgnoreCase)
                || Processes.StartTime(above) is not { } earlier || earlier > start)
                break;
            (pid, start, found) = (parent, earlier, true);
        }

        return found || LaunchRule.Forbidden(WindowsSources.CommandLine(process), ["type"]) is null ? start : null;
    }

    // Программа меняет свои переменные на ходу, и блок может переехать между двумя чтениями.
    private static string[]? ReadEnvironment(SafeProcessHandle process)
    {
        for (var i = 0; ; i++, Thread.Sleep(20))
        {
            var block = Processes.Environment(process);
            if (block is not null || i == 3)
                return block;
        }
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
        if (organization != _publisher)
            return "другой издатель: " + organization;
        return Product is null || WindowsSources.ProductOf(path) is var product && product == Product ? null : "другая программа того же издателя: " + product;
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
            {
                // Отказ держится до перезапуска программы, его не забываем.
                foreach (var old in _modules.Where(m => m.Value.Bad is null).Select(m => m.Key).ToArray())
                    _modules.Remove(old);
            }

            if (!_modules.TryGetValue(key, out state!))
                _modules[key] = state = new Loaded();
        }

        lock (state)
        {
            if (state.Bad is null && Environment.TickCount64 - state.CheckedAt > ModuleCheckEveryMs)
            {
                state.Bad = ModuleCheck.Find(pid, state.Seen, Plugins, OnlyFrom);
                state.CheckedAt = Environment.TickCount64;
            }

            return state.Bad is null ? null : new Rejection(DenialReason.ForeignModule, state.Bad);
        }
    }
}
