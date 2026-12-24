namespace PawsOff.Core;

/// <summary>
/// Подставная охрана: выдаёт правдоподобные события с выдуманными процессами и путями.
/// Ни к каким файлам и процессам не обращается.
/// </summary>
public sealed class DemoGuard : IGuard
{
    private const string Home = @"C:\Users\demo";

    private readonly TimeSpan? _interval;
    private readonly TimeSpan _firstDelay;
    private readonly Lock _gate = new();
    private readonly HashSet<ProcessKey> _live = [];
    private Timer? _timer;
    private int _counter;

    public event Action<DenialAttempt>? Denied;
    public event Action<ProcessKey>? ProcessExited;
    public event Action<ProtectedProgramState>? ProgramChanged;

    /// <param name="interval">Период событий; null — только по вызову <see cref="Emit"/>.</param>
    public DemoGuard(TimeSpan? interval = null, TimeSpan? firstDelay = null)
    {
        _interval = interval;
        _firstDelay = firstDelay ?? TimeSpan.FromSeconds(3);
    }

    /// <summary>Программы, которые будто бы запущены: их папки закроются после <see cref="Close"/>.</summary>
    public HashSet<string> Opened { get; } = [];

    /// <summary>Изобразить, что из программы вышли.</summary>
    public void Close(string id)
    {
        if (!Opened.Remove(id) || Programs.FirstOrDefault(p => p.Id == id) is not { } program)
            return;
        var state = program with { Status = ProtectionStatus.Protected, Problem = null };
        Programs = [.. Programs.Select(p => p.Id == id ? state : p)];
        ProgramChanged?.Invoke(state);
    }

    public GuardActionResult Add(GuardRequest r)
    {
        var entry = ProgramId.Find(Catalog.ProgramCatalog.LoadAll(), r.Id, r.DataPath);
        var opened = Opened.Contains(r.Id);
        var state = new ProtectedProgramState(r.Id, entry?.Name ?? r.Id, entry?.Kind ?? ProgramKind.Other, opened ? ProtectionStatus.Off : ProtectionStatus.Protected,
            r.DataPath, entry?.Publisher, opened ? GuardProblem.Running : null);
        Programs = [.. Programs.Where(p => p.Id != r.Id), state];
        ProgramChanged?.Invoke(state);
        return GuardActionResult.Ok;
    }

    public GuardActionResult Remove(string id)
    {
        Programs = [.. Programs.Where(p => p.Id != id)];
        return GuardActionResult.Ok;
    }

    public IReadOnlyList<ProtectedProgramState> Programs { get; private set; } =
    [
        new("telegram", "Telegram", ProgramKind.Telegram, ProtectionStatus.Protected,
            Home + @"\AppData\Roaming\Telegram Desktop\tdata", "Telegram FZ-LLC", null),
        new("discord", "Discord", ProgramKind.Discord, ProtectionStatus.Observing,
            Home + @"\AppData\Roaming\discord", "Discord Inc.", null),
        new("browsers", "Firefox, Chrome, Edge", ProgramKind.Browser, ProtectionStatus.Off,
            Home + @"\AppData", null, null),
    ];

    public GuardSettings Settings { get; } = new() { SilentDeny = ["explorer.exe", "SearchProtocolHost.exe"] };

    public bool SetPaused(bool paused) => true;

    private static readonly DecoySpot[] Spots = [new("exodus", Home + @"\AppData\Roaming\Exodus"), new("signal", Home + @"\AppData\Roaming\Signal")];
    public DecoyInfo Decoys { get; private set; } = new(true, Spots);
    public event Action<DecoyInfo>? DecoysChanged;

    public GuardActionResult SetDecoys(bool on)
    {
        Decoys = new(on, on ? Spots : []);
        DecoysChanged?.Invoke(Decoys);
        return GuardActionResult.Ok;
    }

    public void Start()
    {
        if (_interval is { } interval)
            _timer = new Timer(_ => Emit(), null, _firstDelay, interval);
    }

    /// <summary>Одна «атака»: чередуются свежий неподписанный вор и старая подписанная программа.</summary>
    public ProcessKey Emit()
    {
        // Пока охранять нечего, и отказывать некому.
        if (Programs.Count == 0)
            return default!;
        var number = Interlocked.Increment(ref _counter);
        var now = DateTimeOffset.Now;
        var thief = number % 2 == 1;
        var process = thief
            ? new ProcessInfo(4000 + number, now, Home + @"\Downloads\crack_setup.exe", null)
            : new ProcessInfo(4000 + number, now, @"C:\Program Files\SyncTool\synctool.exe", "Sync Tool Ltd.");
        var parent = thief
            ? new ProcessInfo(3000 + number, now.AddSeconds(-40), Home + @"\Downloads\keygen.exe", null)
            : new ProcessInfo(700, now.AddHours(-5), @"C:\Windows\explorer.exe", "Microsoft Windows");
        var program = thief && number % 4 == 3 && Programs.Count > 1 ? Programs[1] : Programs[0];
        var files = thief
            ? program.Kind == ProgramKind.Discord
                ? new[] { @"\Local Storage\leveldb\000005.ldb", @"\Local State", @"\Network\Cookies", @"\Preferences" }
                : [@"\key_datas", @"\D877F783D5D3EF8Cs", @"\D877F783D5D3EF8C\maps", @"\settingss"]
            : [@"\settingss"];

        lock (_gate)
            _live.Add(process.Key);

        foreach (var file in files)
        {
            Denied?.Invoke(new DenialAttempt(
                DateTimeOffset.Now,
                process,
                program.Id,
                program.DataPath + file,
                thief ? now : now.AddDays(-90),
                [parent],
                Frozen: thief,
                thief ? ["185.0.2.17:443"] : []));
        }

        return process.Key;
    }

    /// <summary>Изобразить, что процесс завершился сам.</summary>
    public void Exit(ProcessKey process)
    {
        lock (_gate)
            _live.Remove(process);
        ProcessExited?.Invoke(process);
    }

    public Task<GuardActionResult> ApplyAsync(ProcessKey process, UserDecision decision, CancellationToken ct = default)
    {
        lock (_gate)
        {
            // Исчезнувший процесс не ошибка: отказ остаётся в силе, решение принимается.
            if (decision == UserDecision.Quarantine)
                _live.Remove(process);
        }

        return Task.FromResult(GuardActionResult.Ok);
    }

    public void Dispose() => _timer?.Dispose();
}
