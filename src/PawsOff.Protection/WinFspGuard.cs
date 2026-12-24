using System.Diagnostics;
using System.Runtime.InteropServices;
using Fsp;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using PawsOff.Core;

namespace PawsOff.Protection;

/// <summary>
/// Охрана на WinFsp. Том каждого хранилища живёт в папке, куда пишет только SYSTEM, а на месте
/// данных программы стоит ссылка на него. Если служба упадёт, ссылка останется и данные не откроются.
/// Работает только под SYSTEM.
/// </summary>
public sealed class WinFspGuard : IGuard
{
    private static readonly TimeSpan WatchEvery = TimeSpan.FromMilliseconds(500);
    // Повторная попытка поднять том каждые полсекунды забила бы диск и журнал.
    private static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(5);

    private readonly string _mounts;
    private readonly Action<string> _log;
    private readonly Incidents _incidents;
    private readonly List<Vault> _vaults;
    private readonly Lock _gate = new();
    private Timer? _watch;
    private bool _stopped;
    private volatile bool _paused;
    private volatile string? _badge;

    public event Action<DenialAttempt>? Denied;
    public event Action<ProcessKey>? ProcessExited;
    public event Action<ProtectedProgramState>? ProgramChanged;

    private sealed class Vault(VaultConfig config, ProgramIdentity identity)
    {
        public readonly VaultConfig Config = config;
        public readonly ProgramIdentity Identity = identity;
        // Пока на объект есть ссылка, сборщик мусора не снимет точку монтирования.
        public FileSystemHost? Host;
        public SafeFileHandle? Link;
        public ProtectionStatus Status = ProtectionStatus.Off;
        public string? Problem;
        public long RetryAt;
    }

    /// <param name="data">Папка службы, закрытая от всех, кроме SYSTEM.</param>
    /// <param name="mounts">Папка для томов: пользователю только чтение.</param>
    public WinFspGuard(GuardConfig config, string data, string mounts, Action<string>? log = null)
    {
        Settings = config.Settings with { ObservationMode = false }; // shortcut: наблюдение без запрета ещё не сделано
        _mounts = mounts;
        _log = log ?? (_ => { });
        var quarantine = Path.Combine(data, "quarantine");
        Directory.CreateDirectory(quarantine);
        _incidents = new Incidents(Settings, new FirstSeen(Path.Combine(data, "seen.txt")), quarantine);
        _incidents.Denied += a => Denied?.Invoke(a);
        _incidents.Exited += k => ProcessExited?.Invoke(k);
        _vaults = [.. config.Vaults.Select(v => new Vault(v,
            new ProgramIdentity(v.Exe, v.Publisher, Path.Combine(data, $"known-{v.Id}.txt"))))];
    }

    public GuardSettings Settings { get; }

    public IReadOnlyList<ProtectedProgramState> Programs => [.. _vaults.Select(State)];

    private ProtectedProgramState State(Vault v) =>
        new(v.Config.Id, v.Config.Name, v.Config.Kind, _paused ? ProtectionStatus.Off : v.Status, v.Config.ViewPath, v.Config.Publisher, v.Problem);

    public void Start()
    {
        Process.EnterDebugMode(); // иначе процесс с урезанными правами доступа не проверить и не заморозить
        SystemFolders.EnsureReadable(_mounts);
        lock (_gate)
        {
            foreach (var vault in _vaults)
                Raise(vault);
        }

        _watch = new Timer(_ => Watch(), null, WatchEvery, WatchEvery);
        _ = Task.Run(ShowBadge);
    }

    // Только после того, как папки закрыты: рисование занимает время, а охрана без значка обойдётся.
    private void ShowBadge()
    {
        try
        {
            var badge = FolderBadge.Create(_mounts);
            lock (_gate)
            {
                if (_stopped)
                    return;
                _badge = badge;
                foreach (var vault in _vaults.Where(v => v.Status == ProtectionStatus.Protected))
                {
                    SystemFolders.MarkLink(vault.Config.ViewPath, custom: true);
                    ProgramChanged?.Invoke(State(vault));
                }
            }
        }
        catch (Exception ex)
        {
            _log("значок папки не нарисован: " + ex.Message);
        }
    }

    // Тома остаются на месте и пускают всех: если их снять, программы не найдут своих данных.
    // shortcut: файл, открытый посторонним на паузе, остаётся у него открытым и после неё.
    public void SetPaused(bool paused)
    {
        lock (_gate)
        {
            if (_paused == paused)
                return;
            _paused = paused;
            _log(paused ? "охрана выключена до перезагрузки или запуска программы" : "охрана снова включена");
            foreach (var vault in _vaults)
                ProgramChanged?.Invoke(State(vault));
        }
    }

    /// <summary>Снять охрану совсем и вернуть папки программ на место. Только после ключа восстановления.</summary>
    /// <returns>Имена хранилищ, которые вернуть не удалось, с причиной.</returns>
    public IReadOnlyDictionary<string, string> Dismantle()
    {
        var problems = new Dictionary<string, string>();
        lock (_gate)
        {
            _stopped = true;
            foreach (var vault in _vaults)
            {
                Lower(vault);
                if (VaultRestore.Run(vault.Config.RealPath, vault.Config.ViewPath, Mount(vault)) is { } problem)
                    problems[vault.Config.Id] = problem;
                Set(vault, ProtectionStatus.Off, null);
                _log($"{vault.Config.Id}: {problems.GetValueOrDefault(vault.Config.Id, "охрана снята, папка на месте")}");
            }
        }

        return problems;
    }

    private string Mount(Vault vault) => Path.Combine(_mounts, vault.Config.Id);

    // Сбой одного хранилища не должен оставить без охраны остальные.
    private void Raise(Vault vault)
    {
        try
        {
            Protect(vault);
            Set(vault, ProtectionStatus.Protected, null);
            _log($"{vault.Config.Id}: охрана включена");
        }
        catch (Exception ex)
        {
            Lower(vault);
            vault.RetryAt = Environment.TickCount64 + (long)RetryEvery.TotalMilliseconds;
            var problem = ex switch
            {
                DirectoryNotFoundException when !Directory.Exists(vault.Config.RealPath) => GuardProblem.NoData,
                DllNotFoundException => GuardProblem.NoDriver,
                _ => ex.Message,
            };
            // Попытки идут каждые пять секунд, одну и ту же причину пишем один раз.
            if (vault.Status != ProtectionStatus.Error || vault.Problem != problem)
                _log($"{vault.Config.Id}: охрана не включилась: {ex}");
            Set(vault, ProtectionStatus.Error, problem);
        }
    }

    private void Protect(Vault vault)
    {
        var (config, mount) = (vault.Config, Mount(vault));
        if (!Directory.Exists(config.RealPath))
            throw new DirectoryNotFoundException($"Нет папки с данными: {config.RealPath}");
        SystemFolders.EnsurePrivate(config.RealPath);
        EnsureDriver();

        // Пока службы не было, на этом месте могли создать папку или чужую ссылку. Не удаляем, отодвигаем.
        if (Native.GetFileAttributes(config.ViewPath) != Native.InvalidAttributes && !Linked(vault))
        {
            var aside = $"{config.ViewPath}.foreign-{DateTime.Now:yyyyMMdd-HHmmss}";
            Directory.Move(config.ViewPath, aside);
            _log($"{config.Id}: на месте данных было чужое, отложено: {aside}");
        }

        // После жёсткого выключения точка прошлого тома ведёт в никуда, WinFsp на ней падает с 0xC000003A.
        // RemoveDirectory убирает только саму точку или пустую папку.
        if (Native.GetFileAttributes(mount) != Native.InvalidAttributes)
            Native.RemoveDirectory(mount);

        var volume = new GuardedVolume(config.RealPath, config.UserSid, (pid, file) => Allow(vault, pid, file),
            () => _paused ? null : _badge);
        vault.Host = new FileSystemHost(volume) { FileSystemName = "PawsOff" };
        var status = vault.Host.Mount(mount, null, false, 0);
        if (status < 0)
            throw new IOException($"Том не поднялся, 0x{status:X8}");
        if (!Linked(vault))
            SystemFolders.CreateLink(config.ViewPath, mount);
        vault.Link = SystemFolders.HoldLink(config.ViewPath);
        if (!Linked(vault))
            throw new IOException($"Ссылка ведёт не туда: {config.ViewPath}");
        SystemFolders.MarkLink(config.ViewPath, custom: _badge is not null);
        vault.Identity.GuardedFrom(DateTimeOffset.Now);
    }

    // Если WinFsp не загрузится внутри своей обёртки, .NET запомнит неудачу до конца процесса, и следующие
    // попытки будут бесполезны. Поэтому сначала пробуем сами, тем же путём, что и обёртка.
    private static void EnsureDriver()
    {
        var folder = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\WinFsp", "InstallDir", null) as string
            ?? throw new DllNotFoundException("WinFsp не установлен");
        if (!NativeLibrary.TryLoad(Path.Combine(folder, "bin", "winfsp-x64.dll"), out _))
            throw new DllNotFoundException($"WinFsp не загрузился: {folder}");
    }

    private bool Linked(Vault vault) =>
        string.Equals(SystemFolders.LinkTarget(vault.Config.ViewPath), Mount(vault), StringComparison.OrdinalIgnoreCase);

    private bool Allow(Vault vault, int pid, string file)
    {
        if (_paused || vault.Identity.Check(pid) is not { } rejection)
            return true;
        _incidents.Report(pid, rejection, vault.Config.Id, vault.Config.ViewPath + file);
        return false;
    }

    private void Watch()
    {
        // Предыдущий проход ещё не закончился.
        if (!_gate.TryEnter())
            return;
        try
        {
            if (_stopped)
                return;
            foreach (var vault in _vaults)
            {
                if (vault.Status == ProtectionStatus.Protected)
                {
                    var alive = Native.GetFileAttributes(Mount(vault)) is not Native.InvalidAttributes and var a
                                && (a & (uint)FileAttributes.ReparsePoint) != 0 && Linked(vault);
                    if (alive)
                        continue;
                    _log($"{vault.Config.Id}: том пропал, поднимаю заново");
                    Lower(vault);
                    Raise(vault);
                }
                else if (Environment.TickCount64 >= vault.RetryAt)
                {
                    Raise(vault);
                }
            }
        }
        finally
        {
            _gate.Exit();
        }
    }

    private void Set(Vault vault, ProtectionStatus status, string? problem)
    {
        if (vault.Status == status && vault.Problem == problem)
            return;
        (vault.Status, vault.Problem) = (status, problem);
        ProgramChanged?.Invoke(State(vault));
    }

    private static void Lower(Vault vault)
    {
        vault.Link?.Dispose();
        vault.Link = null;
        vault.Host?.Unmount();
        vault.Host?.Dispose();
        vault.Host = null;
    }

    // Завершение и копирование файла занимают до пары секунд, канал в это время не держим.
    public Task<GuardActionResult> ApplyAsync(ProcessKey process, UserDecision decision, CancellationToken ct = default) =>
        Task.Run(() => _incidents.Apply(process, decision), ct);

    public void Dispose()
    {
        _watch?.Dispose();
        lock (_gate)
        {
            _stopped = true;
            foreach (var vault in _vaults)
                Lower(vault);
        }

        _incidents.Dispose();
    }
}
