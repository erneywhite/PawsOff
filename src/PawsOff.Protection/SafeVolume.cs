using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text;
using Fsp;
using Microsoft.Win32.SafeHandles;
using PawsOff.Core.Safe;
using FspFileInfo = Fsp.Interop.FileInfo;
using FspVolumeInfo = Fsp.Interop.VolumeInfo;

namespace PawsOff.Protection;

/// <summary>
/// Open: пускаем по списку. Closing: новых не пускаем, а программа, у которой файл открыт на запись, дописывает.
/// Closed: видны только наши вывески, ключа в памяти нет.
/// </summary>
internal enum SafeState { Closed, Closing, Open }

/// <summary>
/// Том сейфа: снаружи обычная папка, на диске <see cref="SafeStore"/>. Стоит на месте всё время, меняется только то,
/// открыт ли сейф: если снимать том, Проводник показывал бы ошибку вместо «закрыто».
/// </summary>
/// <param name="allow">Пускать ли процесс в открытый сейф. Сбой внутри означает отказ.</param>
/// <param name="signs">Наши файлы в корне, видные всем: значок и, пока закрыто, ярлык «открыть». Имя и путь к файлу.</param>
internal sealed class SafeVolume(string root, string userSid, Func<int, string, uint, bool> allow, Func<SafeState, IReadOnlyDictionary<string, string>> signs)
    : FileSystemBase
{
    /// <summary>Word закрывает файл, пишет рядом новый и переставляет их местами. Между шагами у него ничего не открыто.</summary>
    public static readonly TimeSpan TenantGrace = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Программа файл отпустила, а кэш Windows держит его и дальше, иногда часами. Ждём только, чтобы к нему перестали
    /// обращаться. shortcut: программа, которая закрыла файл, но смотрит в него через отображение в память и потом
    /// вернулась к непрочитанному, получит ошибку. Отличить её от кэша нечем.
    /// </summary>
    public static readonly TimeSpan CacheGrace = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Программа закрыла файл, но пишет в него через отображение в память. Ждём, пока Windows отпустит файл.
    /// shortcut: дольше не ждём, иначе ключ остался бы в памяти на часы. Переделать, если найдётся программа, которой мало.
    /// </summary>
    public static readonly TimeSpan LateGrace = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Программа держит файл открытым, но не читает: плеер на паузе, забытый документ. Ради неё ключ в памяти не держим.
    /// Чтению это безвредно, а откроют сейф снова, и тот же описатель оживёт.
    /// </summary>
    public TimeSpan IdleRead { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Кто просит. В тестах WinFsp нет, и номер процесса даём сами.</summary>
    internal Func<int> Caller { get; init; } = () => GetOperationProcessId();

    /// <summary>
    /// Документ открыт в программе, но в него давно ничего не пишут: экран заблокировали и ушли. Дольше ключ в памяти не
    /// держим. Программа файла не теряет: откроют сейф снова, и она сможет сохранить.
    /// </summary>
    public TimeSpan IdleWrite { get; init; } = TimeSpan.FromMinutes(10);

    // Копирование многих мелких файлов: между двумя файлами у программы ничего не открыто.
    private static readonly TimeSpan JustWrote = TimeSpan.FromSeconds(3);

    private const uint DirectoryFile = 0x1, WriteData = 0x2, AppendData = 0x4;
    private const ulong AllocationUnit = 4096;
    private const int NameInvalid = unchecked((int)0xC0000033), DataError = unchecked((int)0xC000003E), Collision = unchecked((int)0xC0000035),
        PathNotFound = unchecked((int)0xC000003A), WriteProtected = unchecked((int)0xC00000A2), Deleting = unchecked((int)0xC0000056), DiskFull = unchecked((int)0xC000007F);
    private const FileAttributes Kept = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive | FileAttributes.NotContentIndexed;

    // У файлов нет права на запуск: программу из сейфа не запустить, и подменять в нём exe незачем.
    private readonly byte[] _fileRights = Descriptor($"O:{userSid}G:{userSid}D:P(A;;0x1f01df;;;SY)(A;;0x1f01df;;;BA)(A;;0x1f01df;;;{userSid})");
    private readonly byte[] _folderRights = Descriptor($"O:{userSid}G:{userSid}D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FA;;;{userSid})");
    private byte[] Rights(bool folder) => folder ? _folderRights : _fileRights;
    private readonly byte[] _readOnly = Descriptor("O:SYG:SYD:P(A;;FA;;;SY)(A;;FR;;;WD)");

    // Дерево и списки ниже. Чтение и запись содержимого под ней не ждут.
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Live> _lives = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Opened> _opened = [];
    // Номер процесса и когда у него в последний раз видели файл, открытый на запись.
    private readonly Dictionary<int, long> _tenants = [];
    // Кто и когда закрыл файл, в который писал.
    private readonly Dictionary<int, long> _writers = [];
    private bool _hadTenants;
    private long _lockedAt;
    private long _lateAt;
    private SafeStore? _store;
    // Когда в последний раз трогали файл, который программа уже закрыла.
    private long _cacheAt;
    private SafeState _state;

    /// <summary>Один на файл или папку, сколько бы раз их ни открыли.</summary>
    private sealed class Live(string path, SafeNode node)
    {
        public string Path = path;
        public SafeNode Node = node;
        public int Refs;
        public bool Deleted;
        public SafeFile? File;
        public SafeFileHandle? Handle;
        // Записано, но, возможно, ещё не на диске.
        public volatile bool Dirty;
        // Когда в последний раз писали. На файл, а не на открывшего: кэш Windows пишет от имени любого из них.
        public long WroteAt;
        // Создан только что: время изменения у него на диске и так свежее.
        public bool Fresh;
        // Дату назначили явно: Windows перестаёт обновлять её при записи через этот описатель.
        public bool TimeSet;
        public readonly ulong Index = Hash(node.Data);
        public readonly Lock Gate = new();
    }

    private sealed class Opened(Live? live, int pid, bool write, SafeFileHandle? sign = null)
    {
        public readonly Live? Live = live;
        public readonly int Pid = pid;
        public readonly bool Write = write;
        public readonly SafeFileHandle? Sign = sign;
        // Программа его закрыла. Close придёт позже, когда файл отпустит и кэш Windows.
        public bool Released;
        // Когда в последний раз читали.
        public long ReadAt = Environment.TickCount64;
        // И писала в него уже после этого.
        public volatile bool Late;
        public List<Entry>? Entries;
        public bool IsFolder => Sign is null && Live?.Node.IsFolder != false;
    }

    private readonly record struct Entry(string Name, FspFileInfo Info);

    /// <summary>В закрытый сейф заглянули: номер процесса. Из потока тома, ждать нельзя.</summary>
    public Action<int>? Knocked { get; init; }

    /// <summary>
    /// Файлы корня появились (true) или пропали. Без этого открытое окно Проводника показывало бы имена и в закрытом сейфе.
    /// </summary>
    public Action<IReadOnlyList<(string Name, bool Folder)>, bool>? Shown { get; init; }

    public SafeState State
    {
        get
        {
            lock (_gate)
                return _state;
        }
    }

    /// <summary>Файлы, открытые на запись: о них предупреждаем. Когда сейф закрывается, сюда входят и те, что ещё читают: их ждём.</summary>
    public IReadOnlyList<(int Pid, string Path)> Busy
    {
        get
        {
            lock (_gate)
                return [.. _opened.Where(o => o is { Released: false, Live: { Deleted: false, Node.IsFolder: false } } && (o.Write || _state == SafeState.Closing)).Select(o => (o.Pid, o.Live!.Path)).Distinct()];
        }
    }

    /// <summary>Файлы, открытые на запись прямо сейчас: оборви мы их, они останутся недописанными.</summary>
    public IReadOnlyList<string> Writing
    {
        get
        {
            lock (_gate)
                return [.. _opened.Where(o => o is { Released: false, Write: true, IsFolder: false, Live.Deleted: false }).Select(o => o.Live!.Path.TrimStart('\\')).Distinct()];
        }
    }

    /// <summary>Кто-то ещё дописывает или только что дописал и может открыть следующий файл.</summary>
    public bool HasTenants
    {
        get
        {
            lock (_gate)
                return _tenants.Count > 0;
        }
    }

    private volatile bool _lost;

    /// <summary>Записать на диск то, что программа отдала, не вышло, а сказать ей об этом было уже нельзя. Спросили, и отметка снята.</summary>
    public bool TakeLost()
    {
        lock (_gate)
            return (_lost, _lost = false).Item1;
    }

    /// <summary>В закрытый программой файл ещё писали через отображение в память, и Windows его не отпустила.</summary>
    public bool HasLate
    {
        get
        {
            lock (_gate)
                return _opened.Any(o => o.Late);
        }
    }

    /// <summary>В этот файл на диске сейчас могут писать: судить, цел ли он, рано.</summary>
    public bool IsWritten(string data)
    {
        lock (_gate)
            return _opened.Any(o => o is { Write: true, IsFolder: false } && string.Equals(o.Live!.Node.Data, data, StringComparison.OrdinalIgnoreCase));
    }

    public int Unreadable
    {
        get
        {
            lock (_gate)
                return _store?.Unreadable.Count ?? 0;
        }
    }

    /// <param name="store">Переходит к тому. Если прошлый ещё не закрыт до конца, остаётся он.</param>
    public void Unlock(SafeStore store)
    {
        lock (_gate)
        {
            if (_store is null)
                _store = store;
            else
                store.Dispose();
            _tenants.Clear();
            _writers.Clear();
            _state = SafeState.Open;
            Show(true);
        }
    }

    public void Lock()
    {
        lock (_gate)
        {
            if (_state != SafeState.Open)
                return;
            _state = SafeState.Closing;
            var now = _lockedAt = Environment.TickCount64;
            // Не откроет в эти секунды ничего нового, значит, закончил.
            foreach (var (pid, at) in _writers.Where(w => now - w.Value < JustWrote.TotalMilliseconds))
                _tenants[pid] = at + (long)(JustWrote - TenantGrace).TotalMilliseconds;
            foreach (var opened in _opened.Where(o => o is { Released: false, Write: true, IsFolder: false }))
                _tenants[opened.Pid] = now;
            _hadTenants = _tenants.Count > 0;
            Show(false);
        }

        Tick();
    }

    /// <summary>Звать раз в секунду, пока сейф закрывается.</summary>
    /// <param name="grace">Сколько ждать после последнего файла; в тестах меньше.</param>
    public SafeState Tick(TimeSpan? grace = null)
    {
        lock (_gate)
        {
            if (_state != SafeState.Closing)
                return _state;
            var now = Environment.TickCount64;
            foreach (var pid in _tenants.Keys.ToArray())
            {
                if (_opened.Any(o => o.Pid == pid && Writes(o, now)))
                    _tenants[pid] = now;
                else if (now - _tenants[pid] >= (grace ?? TenantGrace).TotalMilliseconds)
                    _tenants.Remove(pid);
            }

            // Кто читает, тот дочитывает.
            if (_tenants.Count > 0 || _opened.Any(o => o is { Released: false, IsFolder: false } && (Writes(o, now) || now - Interlocked.Read(ref o.ReadAt) < IdleRead.TotalMilliseconds)))
                return _state;
            if (_opened.Any(o => !o.IsFolder) && now - Interlocked.Read(ref _cacheAt) < CacheGrace.TotalMilliseconds)
                return _state;
            if (_opened.Any(o => o.Late) && now - Interlocked.Read(ref _lateAt) < LateGrace.TotalMilliseconds)
                return _state;
            // Дописывавшие до последнего видели список файлов, и окно Проводника могло его перечитать.
            if (_hadTenants)
                Show(false);
            Shut();
            return _state;
        }
    }

    private bool Writes(Opened o, long now) => o is { Released: false, Write: true, IsFolder: false }
        && now - Math.Max(_lockedAt, Interlocked.Read(ref o.Live!.WroteAt)) < IdleWrite.TotalMilliseconds;

    // Под _gate. Сначала состояние: иначе чтение из кэша успело бы открыть файл, который мы уже закрыли.
    private void Shut()
    {
        _state = SafeState.Closed;
        // Кого оборвали на записи, тому конец нулями не дописываем: файл выглядел бы целым.
        var cut = _opened.Where(o => o is { Released: false, Write: true, IsFolder: false }).Select(o => o.Live).ToHashSet();
        // Обещанный размер могли и не дописать: пусть проверка посмотрит.
        _lost |= cut.Any(l => l!.Dirty);
        foreach (var live in _lives.Values)
            Release(live, whole: !cut.Contains(live));
        _store?.Dispose();
        _store = null;
    }

    // Файл с ключом внутри закрываем, запись о нём остаётся: через неё Windows дочитает его, когда сейф откроют снова.
    private void Release(Live live, bool whole = true)
    {
        lock (live.Gate)
        {
            if (live.File is { } file)
            {
                _lost |= !Quietly(() =>
                {
                    if (whole)
                        file.Complete();
                    if (live.Dirty)
                        file.Flush();
                }) && live.Dirty;
                live.Dirty = false;
                file.Dispose();
            }

            live.File = null;
            live.Fresh = false;
        }
    }

    // Под _gate. Кто получит больше, чем мы назвали, перечитает папку сам.
    private void Show(bool appeared)
    {
        const int most = 500;
        Quietly(() => Shown?.Invoke([.. _store!.List("").Take(most).Select(n => (n.Name, n.IsFolder))], appeared));
    }

    /// <summary>Ждать больше некого: том снят или дописывающим не хватило времени.</summary>
    public void Drop()
    {
        lock (_gate)
            Shut();
    }

    // Проверка программы читает её файл с диска, поэтому не под _gate.
    /// <param name="known">Кто открыл файл, если он уже открыт. Переименование папки приходит от самой Windows, без номера программы.</param>
    private bool Enter(string name, uint access, int? known = null)
    {
        var pid = known ?? Caller();
        lock (_gate)
        {
            if (_store is null || _state == SafeState.Closed)
                return false;
            // Дописывающего пускаем дальше, но проверяем, как всех: номер процесса мог достаться другой программе.
            if (_state == SafeState.Closing && !_tenants.ContainsKey(pid))
                return false;
        }

        try
        {
            return allow(pid, name, access);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private string? Sign(string name) => name.LastIndexOf('\\') == 0 && signs(State).TryGetValue(name[1..], out var path) ? path : null;
    private static bool IsRoot(string name) => name.Length <= 1;

    // Корзина этого тома. Проводник ищет её и в закрытом сейфе, а на отказ предлагает человеку «очистить испорченную».
    // Поэтому говорим, что её нет и создать нельзя: так отвечает диск, на который нельзя писать.
    private const string Bin = @"\$RECYCLE.BIN";
    private static bool IsBin(string name) => name.StartsWith(Bin, StringComparison.OrdinalIgnoreCase) && (name.Length == Bin.Length || name[Bin.Length] == '\\');
    private int Refuse(string name) => State != SafeState.Open && IsBin(name) ? name.Length == Bin.Length ? STATUS_OBJECT_NAME_NOT_FOUND : PathNotFound : STATUS_ACCESS_DENIED;

    public override int ExceptionHandler(Exception ex) => ex switch
    {
        SafeDamagedException => DataError,
        ObjectDisposedException => STATUS_ACCESS_DENIED,
        _ when (ex.HResult & 0xFFFF0000) == 0x80070000 => GuardedVolume.Status((uint)ex.HResult & 0xFFFF),
        _ => STATUS_UNEXPECTED_IO_ERROR,
    };

    public override int Init(object host0)
    {
        var host = (FileSystemHost)host0;
        host.SectorSize = (ushort)AllocationUnit;
        host.SectorsPerAllocationUnit = 1;
        host.MaxComponentLength = 255;
        // Навсегда значит, что содержимое кэширует сама Windows: без этого каждый мелкий кусок большого файла шёл бы к нам
        // отдельным запросом. Кроме нас в сейф никто не пишет, устареть кэшу не от чего. Списки папок меняются при закрытии.
        host.FileInfoTimeout = uint.MaxValue;
        host.DirInfoTimeout = host.VolumeInfoTimeout = host.SecurityTimeout = 1000;
        host.CaseSensitiveSearch = false;
        host.CasePreservedNames = true;
        host.UnicodeOnDisk = true;
        host.PersistentAcls = true;
        // Иначе о закрытии файла, который только читали, мы узнаём, когда его отпустит кэш, и сейф минутами не закрывается.
        host.PostCleanupWhenModifiedOnly = false;
        host.PassQueryDirectoryPattern = true;
        host.FlushAndPurgeOnCleanup = true;
        host.VolumeCreationTime = (ulong)Directory.GetCreationTimeUtc(root).ToFileTimeUtc();
        return STATUS_SUCCESS;
    }

    public override int GetVolumeInfo(out FspVolumeInfo info)
    {
        info = default;
        var drive = Drive();
        info.TotalSize = (ulong)drive.TotalSize;
        info.FreeSize = (ulong)drive.AvailableFreeSpace;
        return STATUS_SUCCESS;
    }

    private DriveInfo Drive() => new(Path.GetPathRoot(Path.GetFullPath(root))!);

    public override int GetSecurityByName(string name, out uint attributes, ref byte[] security)
    {
        attributes = (uint)FileAttributes.Directory;
        if (Sign(name) is { } sign)
        {
            attributes = (uint)File.GetAttributes(sign);
            if (security is not null)
                security = _readOnly;
            return STATUS_SUCCESS;
        }

        if (!Enter(name, 0))
        {
            // Корень видят все: внутри него в закрытом сейфе только наши вывески.
            if (!IsRoot(name) || State == SafeState.Open)
                return Refuse(name);
            if (security is not null)
                security = _folderRights;
            return STATUS_SUCCESS;
        }

        lock (_gate)
        {
            if (_store?.Find(name[1..]) is not { } node)
                return Missing(name);
            attributes = (uint)AttributesOf(node, new FileInfo(_store.DiskOf(node)).Attributes);
            if (security is not null)
                security = Rights(node.IsFolder);
            return STATUS_SUCCESS;
        }
    }

    // Под _gate.
    private int Missing(string name) =>
        name.LastIndexOf('\\') is > 0 and var at && _store?.Find(name[1..at]) is not { IsFolder: true } ? PathNotFound : STATUS_OBJECT_NAME_NOT_FOUND;

    public override int GetSecurity(object node, object desc, ref byte[] security)
    {
        var opened = (Opened)desc;
        security = opened.Sign is not null ? _readOnly : Rights(opened.IsFolder);
        return STATUS_SUCCESS;
    }

    // Соглашаемся и ничего не меняем: копирование и сохранение через замену назначают права и на отказе бы споткнулись.
    public override int SetSecurity(object node, object desc, AccessControlSections sections, byte[] security) =>
        ((Opened)desc).Live is null ? STATUS_ACCESS_DENIED : STATUS_SUCCESS;

    public override int Create(string name, uint options, uint access, uint attributes, byte[] security, ulong allocation,
        out object node, out object desc, out FspFileInfo info, out string normalized)
    {
        node = desc = null!;
        normalized = null!;
        info = default;
        if (Sign(name) is not null || !Enter(name, access & ~GuardedVolume.Creating | GuardedVolume.Creating))
            return State != SafeState.Open && IsBin(name) ? WriteProtected : STATUS_ACCESS_DENIED;
        if (!CanName(name[(name.LastIndexOf('\\') + 1)..]))
            return NameInvalid;
        lock (_gate)
        {
            if (_store is null)
                return STATUS_ACCESS_DENIED;
            if (_store.Find(name[1..]) is not null)
                return Collision;
            if (Missing(name) == PathNotFound)
                return PathNotFound;
            var folder = (options & DirectoryFile) != 0;
            var made = folder ? _store.CreateFolder(name[1..]) : _store.CreateFile(name[1..]);
            var opened = Hold(name, made, access);
            try
            {
                opened.Live!.Fresh = true;
                if (!folder)
                {
                    Content(opened.Live).Complete();
                    opened.Live.Dirty = true;
                }

                Mark(opened.Live, (FileAttributes)attributes | (folder ? 0 : FileAttributes.Archive));
                info = InfoOf(opened.Live);
            }
            catch
            {
                Abandon(opened.Live!);
                _opened.Remove(opened);
                Quietly(() => _store.Delete(name[1..]));
                throw;
            }

            desc = opened;
            return STATUS_SUCCESS;
        }
    }

    // Имена вида «файл:поток» сюда приходят целиком: потоков в сейфе нет, и метка «из интернета» теряется.
    private static bool CanName(string name)
    {
        try
        {
            return SafeNames.IsAllowed(name) && name.Normalize(NormalizationForm.FormC).Length <= 255;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public override int Open(string name, uint options, uint access,
        out object node, out object desc, out FspFileInfo info, out string normalized)
    {
        node = desc = null!;
        normalized = null!;
        info = default;
        if (Sign(name) is { } sign)
        {
            if ((access & ~Native.ReadOnlyAccess) != 0)
                return STATUS_ACCESS_DENIED;
            var handle = File.OpenHandle(sign, FileMode.Open, FileAccess.Read, FileShare.Read);
            desc = new Opened(null, 0, write: false, handle);
            info = SignInfo(sign);
            return STATUS_SUCCESS;
        }

        if (!Enter(name, access))
        {
            if (!IsRoot(name) || State == SafeState.Open || (access & ~Native.ReadOnlyAccess) != 0)
                return Refuse(name);
            desc = new Opened(null, Caller(), write: false);
            info = ClosedRoot();
            return STATUS_SUCCESS;
        }

        lock (_gate)
        {
            if (_store?.Find(name[1..]) is not { } found)
                return Missing(name);
            var opened = Hold(name, found, access);
            try
            {
                info = InfoOf(opened.Live!);
            }
            catch
            {
                // Windows этого открытия не увидит и закрыть его не попросит: сейф ждал бы его вечно.
                Forget(opened);
                throw;
            }

            desc = opened;
            return STATUS_SUCCESS;
        }
    }

    // Под _gate.
    private Opened Hold(string name, SafeNode node, uint access)
    {
        if (!_lives.TryGetValue(node.Data, out var live))
            _lives[node.Data] = live = new(name, node);
        live.Refs++;
        var opened = new Opened(live, Caller(), (access & (WriteData | AppendData)) != 0);
        _opened.Add(opened);
        return opened;
    }

    // Под _gate. true: больше файл никто не держит.
    private bool Forget(Opened opened)
    {
        var live = opened.Live!;
        _opened.Remove(opened);
        if (--live.Refs > 0)
            return false;
        // Удалённый уже забыт, и под его именем может стоять новый.
        if (_lives.TryGetValue(live.Node.Data, out var known) && known == live)
            _lives.Remove(live.Node.Data);
        return true;
    }

    // Файл на диске открываем только ради содержимого: Проводник тысячами спрашивает одни размеры.
    private SafeFile Content(Live live)
    {
        lock (live.Gate)
        {
            if (live.File is { } file)
                return file;
            ObjectDisposedException.ThrowIf(live.Deleted || _store is null || _state == SafeState.Closed, this);
            var readOnly = File.GetAttributes(live.Node.Data).HasFlag(FileAttributes.ReadOnly);
            return live.File = _store!.OpenFile(live.Node, write: !readOnly, out live.Handle);
        }
    }

    public override int Overwrite(object node, object desc, uint attributes, bool replace, ulong allocation, out FspFileInfo info)
    {
        var live = ((Opened)desc).Live!;
        info = default;
        if (live.Deleted)
            return Deleting;
        // Содержимое всё равно выбрасываем: так заменяется и файл с испорченным заголовком.
        lock (live.Gate)
        {
            if (live.File is null)
            {
                using var handle = File.OpenHandle(live.Node.Data, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                RandomAccess.SetLength(handle, 0);
            }
        }

        var file = Content(live);
        Soil(live);
        file.SetLength(0);
        file.Complete();
        var wanted = (FileAttributes)attributes | FileAttributes.Archive;
        Mark(live, replace ? wanted : wanted | File.GetAttributes(live.Node.Data) & Kept);
        info = InfoOf(live);
        return STATUS_SUCCESS;
    }

    public override void Cleanup(object node, object desc, string name, uint flags)
    {
        var opened = (Opened)desc;
        lock (_gate)
        {
            opened.Released = true;
            if (opened is { Write: true, IsFolder: false })
                _writers[opened.Pid] = Environment.TickCount64;
        }

        if (opened.Live is not { Deleted: false } live)
            return;
        if (!live.Node.IsFolder)
            Interlocked.Exchange(ref _cacheAt, Environment.TickCount64);
        if ((flags & CleanupDelete) == 0)
        {
            // Пока программа ждёт, файл должен оказаться на диске. Проводник при переносе в сейф сразу после этого удаляет
            // оригинал, и пропади тут питание, не осталось бы ни того, ни другого.
            if (live.Dirty && live.File is { } file)
            {
                live.Dirty = false;
                if (!Quietly(() =>
                {
                    file.Complete();
                    file.Flush();
                }))
                    (live.Dirty, _lost) = (true, true);
            }

            return;
        }

        lock (_gate)
        {
            if (_store is null)
                return;
            Abandon(live);
            Quietly(() => _store.Delete(live.Path[1..]));
        }
    }

    // Под _gate. Файла больше нет: что осталось от него в кэше, писать некуда.
    private void Abandon(Live live)
    {
        lock (live.Gate)
        {
            live.Deleted = true;
            live.File?.Dispose();
            live.File = null;
            live.Handle = null;
        }

        _lives.Remove(live.Node.Data);
    }

    public override void Close(object node, object desc)
    {
        var opened = (Opened)desc;
        opened.Sign?.Dispose();
        if (opened.Live is not { } live)
            return;
        lock (_gate)
        {
            if (!Forget(opened))
                return;
        }

        Release(live);
    }

    // Программа уже закрыла файл, сообщить ей об ошибке нельзя.
    private static bool Quietly(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            return false;
        }
    }

    public override unsafe int Read(object node, object desc, IntPtr buffer, ulong offset, uint length, out uint done)
    {
        var opened = (Opened)desc;
        Interlocked.Exchange(ref opened.Released ? ref _cacheAt : ref opened.ReadAt, Environment.TickCount64);
        var target = new Span<byte>((void*)buffer, (int)length);
        done = (uint)(opened.Sign is { } sign ? RandomAccess.Read(sign, target, (long)offset) : Content(opened.Live!).Read((long)offset, target));
        return done == 0 && length != 0 ? STATUS_END_OF_FILE : STATUS_SUCCESS;
    }

    public override unsafe int Write(object node, object desc, IntPtr buffer, ulong offset, uint length,
        bool toEnd, bool constrained, out uint done, out FspFileInfo info)
    {
        var live = ((Opened)desc).Live!;
        var file = Content(live);
        var size = (ulong)file.Length;
        done = 0;
        if (constrained)
        {
            // Запись из кэша не должна удлинять файл.
            if (offset >= size)
            {
                info = InfoOf(live);
                return STATUS_SUCCESS;
            }

            length = (uint)Math.Min(length, size - offset);
        }

        if (desc is Opened { Released: true } late)
        {
            late.Late = true;
            Interlocked.Exchange(ref _cacheAt, Environment.TickCount64);
            Interlocked.Exchange(ref _lateAt, Environment.TickCount64);
        }

        Soil(live);
        file.Write((long)(toEnd ? size : offset), new ReadOnlySpan<byte>((void*)buffer, (int)length));
        if (live.TimeSet && live.Handle is { } handle)
        {
            live.TimeSet = false;
            File.SetLastWriteTimeUtc(handle, DateTime.UtcNow);
        }

        done = length;
        info = InfoOf(live);
        return STATUS_SUCCESS;
    }

    // После аварии проверяем то, что менялось, а время изменения NTFS пишет на диск, когда файл закрывают: правка на месте
    // осталась бы незамеченной. Поэтому ставим его сами, до первой записи.
    private static void Soil(Live live)
    {
        Interlocked.Exchange(ref live.WroteAt, Environment.TickCount64);
        if (live.Dirty)
            return;
        if (!live.Fresh && live.Handle is { IsClosed: false } handle)
        {
            var info = new Native.BasicInfo { Changed = (ulong)DateTime.UtcNow.ToFileTimeUtc() };
            if (Native.SetBasicInfo(handle, 0, ref info, Marshal.SizeOf<Native.BasicInfo>()))
                RandomAccess.FlushToDisk(handle);
        }

        live.Dirty = true;
    }

    public override int Flush(object node, object desc, out FspFileInfo info)
    {
        info = default;
        if (desc is not Opened { Live: { } live } || live.Node.IsFolder)
            return STATUS_SUCCESS;
        live.File?.Flush();
        info = InfoOf(live);
        return STATUS_SUCCESS;
    }

    public override int GetFileInfo(object node, object desc, out FspFileInfo info)
    {
        var opened = (Opened)desc;
        info = opened.Live is { } live ? live.Deleted ? default : InfoOf(live) : opened.Sign is null ? ClosedRoot() : default;
        if (opened.Sign is { } sign)
        {
            info.FileAttributes = (uint)File.GetAttributes(sign);
            info.FileSize = (ulong)RandomAccess.GetLength(sign);
            info.AllocationSize = RoundUp(info.FileSize);
        }

        return opened.Live is { Deleted: true } ? Deleting : STATUS_SUCCESS;
    }

    public override int SetBasicInfo(object node, object desc, uint attributes, ulong created, ulong accessed, ulong written, ulong changed, out FspFileInfo info)
    {
        info = default;
        if (((Opened)desc).Live is not { Deleted: false } live)
            return STATUS_ACCESS_DENIED;
        lock (live.Gate)
        {
            if (attributes != Native.InvalidAttributes)
                Mark(live, (FileAttributes)attributes);
            var path = Disk(live.Node);
            void Set(ulong time, Action<SafeFileHandle, DateTime> byHandle, Action<string, DateTime> byPath)
            {
                if (time == 0)
                    return;
                if (live.Handle is { IsClosed: false } handle && live.File is not null)
                    byHandle(handle, DateTime.FromFileTimeUtc((long)time));
                else
                    byPath(path, DateTime.FromFileTimeUtc((long)time));
            }

            Set(created, File.SetCreationTimeUtc, Directory.SetCreationTimeUtc);
            Set(accessed, File.SetLastAccessTimeUtc, Directory.SetLastAccessTimeUtc);
            Set(written, File.SetLastWriteTimeUtc, Directory.SetLastWriteTimeUtc);
            live.TimeSet |= written != 0;
        }

        info = InfoOf(live);
        return STATUS_SUCCESS;
    }

    private void Mark(Live live, FileAttributes attributes)
    {
        var path = Disk(live.Node);
        // Папку-место помечать «архивной» незачем, а Directory на файле Windows не примет.
        var kept = attributes & (live.Node.IsFolder ? Kept & ~FileAttributes.Archive : Kept);
        File.SetAttributes(path, live.Node.IsFolder ? kept | FileAttributes.Directory : kept == 0 ? FileAttributes.Normal : kept);
    }

    private string Disk(SafeNode node) => _store is { } store ? store.DiskOf(node) : throw new ObjectDisposedException(nameof(SafeVolume));

    public override int SetFileSize(object node, object desc, ulong size, bool allocation, out FspFileInfo info)
    {
        var live = ((Opened)desc).Live!;
        var file = Content(live);
        Soil(live);
        var now = (ulong)file.Length;
        if (size > now)
        {
            // Рост файла мы только запоминаем, поэтому о нехватке места говорим здесь, а не на середине копирования.
            if (SafeFile.SealedLength((long)size) - SafeFile.SealedLength((long)now) > Drive().AvailableFreeSpace)
            {
                info = default;
                return DiskFull;
            }

            if (!allocation)
                file.SetLength((long)size);
        }
        else if (size < now)
        {
            file.SetLength((long)size);
        }

        info = InfoOf(live);
        return STATUS_SUCCESS;
    }

    public override int SetDelete(object node, object desc, string name, bool delete)
    {
        if (((Opened)desc).Live is not { Deleted: false } live || IsRoot(live.Path))
            return STATUS_ACCESS_DENIED;
        lock (_gate)
            return delete && live.Node.IsFolder && _store is { } store && (store.List(live.Path[1..]).Count > 0 || store.HasUnreadable(live.Path[1..])) ? STATUS_DIRECTORY_NOT_EMPTY : STATUS_SUCCESS;
    }

    public override int Rename(object node, object desc, string from, string to, bool replace)
    {
        if (Sign(from) is not null || Sign(to) is not null || !Enter(to, GuardedVolume.Creating, ((Opened)desc).Pid))
            return STATUS_ACCESS_DENIED;
        if (!CanName(to[(to.LastIndexOf('\\') + 1)..]))
            return NameInvalid;
        var live = ((Opened)desc).Live!;
        lock (_gate)
        {
            if (_store is null || live.Deleted)
                return STATUS_ACCESS_DENIED;
            if (Missing(to) == PathNotFound)
                return PathNotFound;
            if (_store.Find(to[1..]) is { } old && old.Data != live.Node.Data)
            {
                if (!replace)
                    return Collision;
                // Заменить файл, который кто-то держит, не даёт и сама Windows.
                if (old.IsFolder || live.Node.IsFolder || _opened.Any(o => !o.Released && o.Live?.Node.Data == old.Data))
                    return STATUS_ACCESS_DENIED;
                if (_lives.TryGetValue(old.Data, out var gone))
                    Abandon(gone);
            }

            var moved = _store.Move(from[1..], to[1..], replace);
            _lives.Remove(live.Node.Data);
            live.Node = moved;
            _lives[moved.Data] = live;
            foreach (var other in _lives.Values)
            {
                if (other == live)
                    other.Path = to;
                else if (other.Path.StartsWith(from + '\\', StringComparison.OrdinalIgnoreCase))
                    other.Path = to + other.Path[from.Length..];
            }

            return STATUS_SUCCESS;
        }
    }

    public override bool ReadDirectoryEntry(object node, object desc, string pattern, string marker,
        ref object context, out string name, out FspFileInfo info)
    {
        var opened = (Opened)desc;
        if (context is not int index)
        {
            if (opened.Entries is null || marker is null)
                opened.Entries = List(opened, pattern);
            index = marker is null ? 0 : opened.Entries.FindIndex(e => string.CompareOrdinal(e.Name, marker) > 0);
            if (index < 0)
                index = opened.Entries.Count;
        }

        if (index >= opened.Entries!.Count)
        {
            name = null!;
            info = default;
            return false;
        }

        (name, info) = opened.Entries[index];
        context = index + 1;
        return true;
    }

    private List<Entry> List(Opened opened, string? pattern)
    {
        var entries = new List<Entry>();
        bool Fits(string name) => pattern is null || FileSystemName.MatchesWin32Expression(pattern, name);
        lock (_gate)
        {
            // Проводник держит папку открытой и после закрытия сейфа. Список по старому описателю уже не отдаём.
            // Номер процесса Windows сообщает только при открытии.
            var pid = opened.Pid;
            if (opened.Live is not { Deleted: false } live || _store is null || _state != SafeState.Open && !_tenants.ContainsKey(pid))
            {
                if (_state != SafeState.Open)
                    Knocked?.Invoke(pid);
                if (opened.Live is null || IsRoot(opened.Live.Path))
                    entries.AddRange(signs(_state).Where(s => Fits(s.Key)).Select(s => new Entry(s.Key, SignInfo(s.Value))));
            }
            else
            {
                if (!IsRoot(live.Path))
                {
                    var self = InfoOf(live);
                    entries.Add(new(".", self));
                    entries.Add(new("..", self));
                }

                // Даты и размеры одним проходом: по запросу на файл сто тысяч имён читались бы секундами.
                var exact = pattern is not null && pattern.IndexOfAny(['*', '?', '<', '>', '"']) < 0;
                var disk = exact ? [] : new DirectoryInfo(_store.DiskOf(live.Node) is var place && IsRoot(live.Path) ? _store.RootPlace : place)
                    .EnumerateFiles("*", new EnumerationOptions { AttributesToSkip = 0 }).ToDictionary(f => f.FullName, StringComparer.OrdinalIgnoreCase);
                foreach (var child in exact ? (_store.Find((live.Path + '\\' + pattern).Trim('\\')) is { } one ? [one] : []) : _store.List(live.Path[1..]))
                {
                    if (exact || Fits(child.Name))
                        entries.Add(new(child.Name, Sealed(child, InfoOf(child, disk.GetValueOrDefault(child.Data)))));
                }
            }
        }

        entries.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        return entries;
    }

    private FspFileInfo InfoOf(Live live)
    {
        var info = InfoOf(live.Node, null, live);
        info.IndexNumber = live.Index;
        return info;
    }

    private FspFileInfo InfoOf(SafeNode node, FileInfo? known, Live? live = null)
    {
        var disk = known ?? new FileInfo(Disk(node));
        var info = Info(AttributesOf(node, disk.Attributes), 0, disk);
        if (!node.IsFolder)
        {
            // У открытого файла размер мог вырасти, а на диск это ещё не записано.
            live ??= _lives.GetValueOrDefault(node.Data);
            info.FileSize = (ulong)(live?.File?.Length ?? SafeFile.PlainLength(disk.Length));
            info.AllocationSize = RoundUp(info.FileSize);
        }

        info.IndexNumber = Hash(node.Data);
        return info;
    }

    // Для Проводника файл «зашифрован»: миниатюры таких он не складывает в свой кэш на диске C, а там лежали бы картинки
    // почти в полный размер. Только в списке папки: узнай об этом копирование, Windows зашифровала бы копию снаружи своим EFS.
    private static FspFileInfo Sealed(SafeNode node, FspFileInfo info)
    {
        if (!node.IsFolder)
            info.FileAttributes = info.FileAttributes & ~(uint)FileAttributes.Normal | (uint)FileAttributes.Encrypted;
        return info;
    }

    private static FileAttributes AttributesOf(SafeNode node, FileAttributes disk) =>
        node.IsFolder ? disk & Kept & ~FileAttributes.Archive | FileAttributes.Directory : (disk & Kept) is 0 ? FileAttributes.Normal : disk & Kept;

    private FspFileInfo ClosedRoot() => Info(FileAttributes.Directory, 0, new DirectoryInfo(root));

    private static FspFileInfo SignInfo(string path)
    {
        var file = new FileInfo(path);
        // Настройки папки Проводник показывать не должен.
        var attributes = file.Extension.Equals(".ini", StringComparison.OrdinalIgnoreCase) ? file.Attributes | FileAttributes.Hidden | FileAttributes.System : file.Attributes;
        return Info(attributes, (ulong)file.Length, file);
    }

    private static FspFileInfo Info(FileAttributes attributes, ulong size, FileSystemInfo times) => new()
    {
        FileAttributes = (uint)attributes,
        FileSize = size,
        AllocationSize = RoundUp(size),
        CreationTime = (ulong)times.CreationTimeUtc.ToFileTimeUtc(),
        LastAccessTime = (ulong)times.LastAccessTimeUtc.ToFileTimeUtc(),
        LastWriteTime = (ulong)times.LastWriteTimeUtc.ToFileTimeUtc(),
        ChangeTime = (ulong)times.LastWriteTimeUtc.ToFileTimeUtc(),
    };

    // FNV-1a. Одинаковый номер у двух файлов читается как «это один и тот же файл».
    private static ulong Hash(string text)
    {
        var hash = 14695981039346656037UL;
        foreach (var c in text)
            hash = (hash ^ char.ToUpperInvariant(c)) * 1099511628211UL;
        return hash;
    }

    private static ulong RoundUp(ulong size) => (size + AllocationUnit - 1) / AllocationUnit * AllocationUnit;

    private static byte[] Descriptor(string sddl)
    {
        var descriptor = new RawSecurityDescriptor(sddl);
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        return bytes;
    }
}
