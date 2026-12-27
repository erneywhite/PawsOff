using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fsp;
using Microsoft.Win32.SafeHandles;
using PawsOff.Core;
using PawsOff.Core.Safe;

namespace PawsOff.Protection;

/// <summary>
/// Сейф в страже: держит том, хранит ключ этой Windows, открывает по просьбе окна и закрывает сам. Открыт ли сейф,
/// знает только память: после любого перезапуска он закрыт.
/// </summary>
public sealed class SafeKeeper : ISafe, IDisposable
{
    /// <summary>Дольше сейф открытым не бывает, даже если экран не блокируют.</summary>
    public static readonly TimeSpan LongestOpen = TimeSpan.FromHours(12);
    /// <summary>На столько от последнего ввода PIN можно продлить без нового.</summary>
    public static readonly TimeSpan LongestExtended = TimeSpan.FromHours(4);
    private static readonly TimeSpan WatchEvery = TimeSpan.FromSeconds(1);
    private const long RetryMs = 5000, AskAgainMs = 60_000, KnockAgainMs = 500, StopMs = 4000, LeaveMs = 15_000, CheckAgainMs = 5000, ShortcutAgainMs = 30_000;
    private const string Id = "safe", NewKey = SafeKey.FileName + ".new";

    /// <summary>Что помним о сейфе. Ключ завёрнут для SYSTEM этой Windows и в другой не откроется.</summary>
    internal sealed record Stored
    {
        public required string Place { get; init; }
        public required string View { get; init; }
        public required string UserSid { get; init; }
        /// <summary>На каком языке у человека Windows; null, если окно ещё не говорило.</summary>
        public bool? Russian { get; init; }
        public required byte[] Key { get; init; }
        /// <summary>Хеши фраз: которой завёрнут и которой завернём, если смена не дошла до конца.</summary>
        public required byte[] Phrase { get; init; }
        public byte[]? NextPhrase { get; init; }
        public IReadOnlyList<SafeProgram> Programs { get; init; } = [];
        /// <summary>Права отдали человеку при аварийном выходе: прежде чем снова верить папке, её надо закрыть.</summary>
        public bool Released { get; init; }
        /// <summary>Номер папки на диске. На место настоящей могли поставить копию.</summary>
        public string? PlaceId { get; init; }
        /// <summary>Сейф открыт с этого времени. Осталось после запуска стража, значит, закрыться он не успел.</summary>
        public DateTimeOffset? OpenedAt { get; init; }
        /// <summary>Проверить всё, что менялось с этого времени. Живёт, пока проверка не дойдёт до конца.</summary>
        public DateTimeOffset? CheckSince { get; init; }
        public DateTimeOffset? CheckedAt { get; init; }
        /// <summary>Последняя проверка была полной, по просьбе человека.</summary>
        public bool CheckedAll { get; init; }
        /// <summary>Файлы на диске, которые не прочитались.</summary>
        public IReadOnlyList<string> Damaged { get; init; } = [];
    }

    /// <summary>По пути к файлам сейфа лежит не та папка, которую мы закрывали. Своей она станет после ключа восстановления.</summary>
    private sealed class StrangerException(string message) : IOException(message);

    private sealed record Spoken(string Sid, bool Russian);

    /// <summary>Кого пускать. Том читает это без блокировок: под ними мы сами ждём том.</summary>
    private sealed record Door(string Sid, int Session, IReadOnlyDictionary<string, ProgramIdentity> Programs);

    private readonly string _file, _copies, _mount;
    private readonly Func<byte[], bool> _isCurrentPhrase;
    private readonly Func<IEnumerable<string>> _taken;
    private readonly Action<string> _log;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<string, long> _asked = new(StringComparer.OrdinalIgnoreCase);
    private Stored? _stored;
    private SafeVolume? _volume;
    private FileSystemHost? _host;
    private SafeFileHandle? _link, _hold, _shortcut;
    private long _shortcutAt;
    private string? _shortcutError;
    // Куда ведёт ссылка в профиле. Номер у тома каждый раз новый.
    private string? _target;
    private volatile Door? _door;
    private volatile bool _otherPhrase;
    private volatile Spoken? _spoken;
    private string? _problem;
    private long _retryAt, _knockedAt = long.MinValue / 2;
    // По часам, которые нельзя перевести.
    private long _pinAt;
    private TimeSpan _limit;
    private DateTimeOffset? _until;
    private Timer? _watch;
    private bool _stopped;
    private SafeStatus _told;
    private int _busy, _unreadable;
    private Task _telling = Task.CompletedTask;
    private readonly CancellationTokenSource _stop = new();
    // Проверка идёт; испорченные файлы пора посмотреть ещё раз: их могли заменить или удалить.
    private bool _checking, _recheck;
    private long _checkAt;
    private IReadOnlyList<string> _damaged = [];
    // Полная проверка: просили, идёт, сколько прочитано (−1: не идёт), почему не вышла.
    private bool _wantAll, _all;
    private CancellationTokenSource? _round;
    private volatile int _percent = -1;
    private int _toldPercent = -1;
    private string? _checkProblem;

    public event Action<SafeInfo>? Changed;
    public event Action<SafeKnock>? Knocked;

    /// <param name="data">Папка службы, закрытая от всех, кроме SYSTEM.</param>
    /// <param name="mounts">Папка для томов.</param>
    /// <param name="isCurrentPhrase">Та ли это фраза восстановления, что действует сейчас. Приходит её хеш.</param>
    /// <param name="taken">Папки под охраной.</param>
    public SafeKeeper(string data, string mounts, Func<byte[], bool> isCurrentPhrase, Func<IEnumerable<string>> taken, Action<string> log, TimeProvider? time = null)
    {
        (_file, _copies) = (Path.Combine(data, "safe.json"), Path.Combine(data, "safe"));
        _mount = Path.Combine(mounts, Id);
        (_isCurrentPhrase, _taken, _log, _time) = (isCurrentPhrase, taken, log, time ?? TimeProvider.System);
    }

    public void Start()
    {
        lock (_gate)
        {
            _stored = Load();
            if (_stored is not null)
            {
                Interrupted();
                Raise();
            }

            _watch = new Timer(_ => Background.Run(Watch, _log), null, WatchEvery, WatchEvery);
        }

        SettlePhrase();
    }

    // Под _gate. Сейф остался без присмотра открытым: что в нём менялось, надо перечитать.
    private void Interrupted()
    {
        if (_stored is { OpenedAt: { } at } s)
            SaveQuietly(s with { CheckSince = s.CheckSince ?? at, OpenedAt = null });
    }

    private void SaveQuietly(Stored stored)
    {
        try
        {
            Save(stored);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log("сейф: запись о нём не сохранилась: " + ex.Message);
        }
    }

    // Без PIN: ключ этой Windows у нас и так есть, а человек после аварии про сейф может и не вспомнить.
    private void Check(Stored s, bool all, CancellationTokenSource round)
    {
        string? problem = null;
        try
        {
            if (Unwrap(s) is not { } key)
            {
                problem = SafeProblem.NeedPhrase;
                return;
            }

            var started = _time.GetUtcNow();
            IReadOnlyList<SafeDamage> found;
            var seen = 0;
            long total = all ? Math.Max(1, SizeOf(s.Place)) : 1, done = 0;
            using (var store = SafeStore.Open(s.Place, key))
                found = SafeCheck.Run(store, data =>
                {
                    var fits = all || s.Damaged.Contains(data) || s.CheckSince is { } since && ChangedAfter(data, since - TimeSpan.FromMinutes(1));
                    seen += fits ? 1 : 0;
                    return fits;
                }, round.Token, all ? read => _percent = (int)Math.Min(99, (done += read) * 100 / total) : null);
            // Диск отключили посреди проверки: пропавшие файлы сошли бы за удалённые.
            if (!File.Exists(Path.Combine(s.Place, SafeKey.FileName)))
                throw new FileNotFoundException("папка сейфа пропала");
            lock (_gate)
            {
                if (_stopped || round.IsCancellationRequested || _stored is not { } now || now.Place != s.Place)
                    return;
                // Сейф открыли, и в этот файл прямо сейчас пишут.
                found = [.. found.Where(f => s.Damaged.Contains(f.Data) || !ChangedAfter(f.Data, started) && _volume?.IsWritten(f.Data) != true)];
                _damaged = [.. found.Where(f => f.Path.Length > 0).Select(f => f.Path)];
                Save(now with { Damaged = [.. found.Select(f => f.Data)], CheckSince = null,
                    CheckedAt = all || s.CheckSince is not null ? _time.GetUtcNow() : now.CheckedAt,
                    CheckedAll = all || s.CheckSince is null && now.CheckedAll });
                _log($"сейф проверен{(all ? " целиком" : s.CheckSince is null ? "" : " после аварии")}: файлов {seen}, не читается {found.Count}");
                if (!all)
                    Tell();
            }
        }
        catch (OperationCanceledException)
        {
            _log("проверка сейфа остановлена");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problem = ex is SafeDamagedException ? SafeProblem.Damaged : GuardProblem.NoData;
            _log($"сейф не проверен{(all ? "" : ", повторю")}: {ex.Message}");
        }
        finally
        {
            lock (_gate)
            {
                (_checking, _checkAt, _round) = (false, Environment.TickCount64 + CheckAgainMs, null);
                round.Dispose();
                // Остановили и тут же попросили снова: ход и итог уже не наши.
                if (all && _all)
                {
                    (_all, _percent, _checkProblem) = (false, -1, problem);
                    if (!_stopped)
                        Tell();
                }
            }
        }
    }

    private static long SizeOf(string place) => new DirectoryInfo(place)
        .EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 }).Sum(f => f.Length);

    public string? CheckAll()
    {
        lock (_gate)
        {
            if (_stored is null || _stopped)
                return SafeProblem.None;
            if (_volume is null)
                return _problem ?? GuardProblem.Unknown;
            if (_wantAll || _all)
                return null;
            (_wantAll, _percent, _checkProblem) = (true, 0, null);
            // Полная покроет и ту, что идёт после аварии.
            _round?.Cancel();
            Tell();
            return null;
        }
    }

    public void StopCheck()
    {
        lock (_gate)
        {
            if (DropCheck())
                Tell();
        }
    }

    // Под _gate. Проверку после аварии не отменяем: о ней не просили, и она начнётся снова сама.
    private bool DropCheck()
    {
        if (!_wantAll && !_all)
            return false;
        if (_all)
            _round?.Cancel();
        (_wantAll, _all, _percent) = (false, false, -1);
        return true;
    }

    // Дату изменения Проводник при копировании ставит старую, а эту меняет только сама NTFS.
    private static bool ChangedAfter(string path, DateTimeOffset time)
    {
        using var file = Native.CreateFile(@"\\?\" + path, Native.ReadAttributes, Native.ShareAll, IntPtr.Zero, Native.OpenExisting, Native.BackupSemantics, IntPtr.Zero);
        return !file.IsInvalid && Native.GetBasicInfo(file, 0, out var info, System.Runtime.InteropServices.Marshal.SizeOf<Native.BasicInfo>())
            && info.Changed >= (ulong)time.ToFileTime();
    }

    // Испорчены оба файла: сейф цел и откроется фразой, а страж из-за него падать не должен.
    private Stored? Load()
    {
        foreach (var path in new[] { _file, _file + TwinFile.Copy }.Where(File.Exists))
        {
            try
            {
                return JsonSerializer.Deserialize<Stored>(File.ReadAllBytes(path));
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                _log($"сейф: {path} не читается: {ex.Message}");
            }
        }

        return null;
    }

    // Сначала копию: оборвись мы между ними, запись воскресла бы из неё.
    private void DropRecord()
    {
        File.Delete(_file + TwinFile.Copy);
        File.Delete(_file);
    }

    private void Save(Stored stored)
    {
        TwinFile.Write(_file, JsonSerializer.SerializeToUtf8Bytes(stored));
        _stored = stored;
    }

    public SafeInfo Info
    {
        get
        {
            lock (_gate)
                return Look();
        }
    }

    // Под _gate.
    private SafeInfo Look()
    {
        if (_stored is not { } s)
            return SafeInfo.None;
        var status = _volume?.State switch
        {
            null => SafeStatus.Error,
            SafeState.Open => SafeStatus.Open,
            SafeState.Closing => SafeStatus.Closing,
            _ => SafeStatus.Closed,
        };
        return new(status, s.View, s.Place, status == SafeStatus.Open ? _until : null, _otherPhrase, _volume is null ? _problem : null)
        {
            Programs = s.Programs, Unreadable = _volume?.Unreadable ?? 0,
            CheckedAt = s.CheckedAt, CheckedAll = s.CheckedAll, Checking = _percent is >= 0 and var percent ? percent : null, CheckProblem = _checkProblem, Damaged = s.Damaged.Count, DamagedFiles = status == SafeStatus.Open ? _damaged : [],
            Busy = [.. (_volume?.Busy ?? []).Select(w => new SafeBusy(NameOf(w.Pid), w.Path.TrimStart('\\')))],
        };
    }

    private static string NameOf(int pid)
    {
        using var process = Processes.Open(pid, Native.ProcessQueryLimited);
        return !process.IsInvalid && Processes.ImagePath(process) is { } path ? path : pid.ToString();
    }

    // Под _gate, но сообщаем уже без неё: обработчик спросит нас снова.
    private void Tell()
    {
        var info = Look();
        (_told, _busy, _unreadable, _toldPercent) = (info.Status, info.Busy.Count, info.Unreadable, info.Checking ?? -1);
        // По очереди: приди старое последним, окно так и показывало бы его.
        _telling = _telling.ContinueWith(_ => Background.Run(() => Changed?.Invoke(info), _log), TaskScheduler.Default);
    }

    public string? Create(SafeOwner owner, string place, string view, string phrase, bool old)
    {
        if (UserProfiles.Folder(owner.Sid) is not { } profile || SafePlace.View(profile, view) is not { } shown)
            return SafeProblem.BadPlace;
        if (SafePlace.Problem(profile, place, _taken(), SafePlace.Clouds()) is { } bad)
            return bad;
        // Нашу показываем одинаково, а чужой сейф Cryptomator заперт паролем как есть.
        if (!old || RecoveryKey.IsWellFormed(phrase))
            phrase = RecoveryKey.Format(phrase);
        string? problem;
        lock (_gate)
        {
            if (_stopped)
                return GuardProblem.Unknown;
            // Тот же сейф принимаем заново: так его возвращают, когда ключ этой Windows пропал.
            if (_stored is { } known && !(old && Same(known.Place, place)))
                return SafeProblem.Already;
            if (old && _stored is not null)
                shown = _stored.View;
            else if (Native.GetFileAttributes(shown) != Native.InvalidAttributes || DataPathsCross(place, shown))
                return SafeProblem.NotEmpty;
            try
            {
                problem = old ? Adopt(owner, place, shown, phrase) : Make(owner, place, shown, phrase);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
            {
                _log("сейф не создан: " + ex);
                problem = ex is SafeDamagedException ? SafeProblem.Damaged : GuardProblem.NotSaved;
            }

            if (problem is null)
            {
                Raise();
                Tell();
            }
        }

        if (problem is null)
            SettlePhrase();
        return problem;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static bool DataPathsCross(string a, string b) => Core.Catalog.DataLocator.Contains(a, b) || Core.Catalog.DataLocator.Contains(b, a);

    private string? Make(SafeOwner owner, string place, string view, string phrase)
    {
        using (SystemFolders.HoldParent(place))
        {
            Directory.CreateDirectory(place);
            using var hold = SystemFolders.HoldLink(place);
            if (!VaultTake.IsPlainFolder(hold))
                return SafeProblem.BadPlace;
            // Сначала пусто, и только потом закрываем: в чужой папке права не трогаем.
            if (Directory.EnumerateFileSystemEntries(place).Any())
                return SafeProblem.NotEmpty;
            var ours = false;
            return OrGiveBack(owner, place, () => ours, () =>
            {
                VaultTake.Share(place, owner.Sid, full: false);
                if (Directory.EnumerateFileSystemEntries(place).Any())
                    return SafeProblem.NotEmpty;
                ours = true;
                SafeStore.Create(place, phrase).Dispose();
                File.WriteAllText(Path.Combine(place, SafeInfo.ReadMe), About, Encoding.UTF8);
                // Читаем с диска то, что записали: фраза должна открывать сейф уже сейчас, а не когда понадобится.
                return Remember(owner, place, view, phrase, hold);
            });
        }
    }

    // Под _gate. Не вышло, значит, папка снова человека. Ту, что уже была нашим сейфом, оставляем закрытой.
    private string? OrGiveBack(SafeOwner owner, string place, Func<bool> clean, Func<string?> act)
    {
        var done = _stored is not null;
        try
        {
            var problem = act();
            done |= problem is null;
            return problem;
        }
        finally
        {
            if (!done)
                Background.Run(() =>
                {
                    DropRecord();
                    if (clean())
                        foreach (var entry in new DirectoryInfo(place).EnumerateFileSystemInfos().ToArray())
                        {
                            if (entry is DirectoryInfo folder)
                                folder.Delete(recursive: true);
                            else
                                entry.Delete();
                        }

                    VaultTake.Share(place, owner.Sid, full: true);
                }, _log);
        }
    }

    private string? Adopt(SafeOwner owner, string place, string view, string phrase)
    {
        string[] needed = [SafeKey.FileName, SafeKey.ConfigName];
        // У известного сейфа пропавшее вернём из своей копии.
        if (needed.Any(n => !File.Exists(Path.Combine(place, n)) && (_stored is null || !File.Exists(Path.Combine(_copies, n)))))
            return SafeProblem.NotSafe;
        if (_volume is { State: not SafeState.Closed })
            return SafeProblem.Busy;
        using (SystemFolders.HoldParent(place))
        using (var hold = SystemFolders.HoldLink(place))
        {
            if (!VaultTake.IsPlainFolder(hold))
                return SafeProblem.BadPlace;
            if (_stored is { } known)
                foreach (var name in needed.Where(n => !File.Exists(Path.Combine(place, n))))
                    Repair(known, name);
            // Фразу проверяем до прав: чужую папку, которую нам не открыть, не трогаем.
            using (var key = SafeKey.Unlock(File.ReadAllBytes(Path.Combine(place, SafeKey.FileName)), phrase))
            {
                if (key is null)
                    return SafeProblem.WrongPhrase;
                SafeConfig.Read(File.ReadAllText(Path.Combine(place, SafeKey.ConfigName)), key);
            }

            Lower();
            return OrGiveBack(owner, place, () => false, () =>
            {
                if (VaultTake.Share(place, owner.Sid, full: false) is { } link)
                {
                    // Писать через неё SYSTEM стал бы в чужое место.
                    _log("сейф: внутри ссылка, не беру: " + link);
                    return SafeProblem.Damaged;
                }

                return Remember(owner, place, view, phrase, hold);
            });
        }
    }

    private string? Remember(SafeOwner owner, string place, string view, string phrase, SafeFileHandle folder)
    {
        using var key = SafeKey.Unlock(File.ReadAllBytes(Path.Combine(place, SafeKey.FileName)), phrase);
        if (key is null)
            return SafeProblem.Damaged;
        SafeConfig.Read(File.ReadAllText(Path.Combine(place, SafeKey.ConfigName)), key);
        SystemFolders.EnsurePrivate(_copies);
        foreach (var name in new[] { SafeKey.FileName, SafeKey.ConfigName })
            TwinFile.Replace(Path.Combine(_copies, name), File.ReadAllBytes(Path.Combine(place, name)));
        var raw = key.Whole.ToArray();
        try
        {
            Save(new()
            {
                Place = place, View = view, UserSid = owner.Sid, Phrase = RecoveryKey.Hash(phrase), Programs = _stored?.Programs ?? [],
                // Возвращают тот же сейф, а проверить его после аварии ещё не успели.
                CheckSince = _stored?.CheckSince ?? _stored?.OpenedAt, Damaged = _stored?.Damaged ?? [],
                Key = ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser), PlaceId = VaultTake.Identity(folder),
            });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }

        _log($"сейф: {view}, файлы в {place}");
        return null;
    }

    private const string About = """
        В этой папке лежит сейф Pawsoff. Файлы зашифрованы. Не удаляй и не переименовывай их: сейф потеряет содержимое.
        Открыть его можно двумя способами.
        1. Поставь Pawsoff, выбери «У меня уже есть сейф», покажи эту папку и введи ключ восстановления.
        2. Без Pawsoff: программа Cryptomator (cryptomator.org). Скопируй папку, добавь копию как существующее хранилище. Пароль: ключ восстановления, с дефисами.
        Потеряешь ключ восстановления и переустановишь Windows, файлы не вернёт никто.
        Пока Pawsoff установлен, ключ сейфа хранится и на этом компьютере, его бережёт Windows. От программ с правами администратора и от того, кто унёс компьютер, сейф не защищает: от кражи поможет BitLocker.

        This folder is a Pawsoff safe. The files are encrypted. Do not delete or rename them: the safe will lose its contents.
        There are two ways to open it.
        1. Install Pawsoff, choose "I already have a safe", point to this folder and enter the recovery key.
        2. Without Pawsoff: use Cryptomator (cryptomator.org). Copy the folder and add the copy as an existing vault. The password is the recovery key, with the dashes.
        If you lose the recovery key and reinstall Windows, nobody can get these files back.
        While Pawsoff is installed, the safe key is also kept on this computer, protected by Windows. The safe does not protect the files from programs with administrator rights or from someone who took the computer: BitLocker helps against theft.
        """;

    // Под _gate. Сбой сейфа не должен задеть охрану программ, поэтому наружу ничего не бросаем.
    private void Raise()
    {
        var s = _stored!;
        try
        {
            if (!Directory.Exists(s.Place))
                throw new DirectoryNotFoundException(s.Place);
            WinFspGuard.EnsureDriver();
            SystemFolders.EnsureReadable(Path.GetDirectoryName(_mount)!);
            Draw(s);
            _hold = HoldPlace(s);
            if (s.Released)
            {
                if (VaultTake.Share(s.Place, s.UserSid, full: false) is not null)
                    throw new SafeDamagedException("в папке сейфа появились ссылки");
            }
            else if (!VaultTake.IsOurs(_hold))
            {
                throw new StrangerException("у папки сейфа другой владелец");
            }

            if (s.Released || s.PlaceId is null)
                Save(s = s with { Released = false, PlaceId = VaultTake.Identity(_hold) });

            if (Native.GetFileAttributes(_mount) != Native.InvalidAttributes)
                Native.RemoveDirectory(_mount);
            var volume = new SafeVolume(s.Place, s.UserSid, Allow, Signs) { Knocked = Knock, Shown = Show };
            _host = new FileSystemHost(volume) { FileSystemName = "PawsOff" };
            // Через диспетчер томов Windows. Иначе Проводник считает сейф частью диска C и удалённое из него кладёт в общую
            // корзину, расшифрованным. А так корзина у тома своя, внутри сейфа.
            var status = _host.Mount(@"\\.\" + _mount, null, false, 0);
            if (status < 0)
                throw new IOException($"Том не поднялся, 0x{status:X8}");
            _target = SystemFolders.VolumeName(_mount) ?? throw new IOException("Windows не дала тому имени");
            Link(s);
            (_volume, _problem) = (volume, null);
            _log("сейф на месте, закрыт");
        }
        catch (Exception ex)
        {
            Lower();
            _retryAt = Environment.TickCount64 + RetryMs;
            var problem = ex switch
            {
                DirectoryNotFoundException when !Directory.Exists(s.Place) => GuardProblem.NoData,
                DllNotFoundException => GuardProblem.NoDriver,
                SafeDamagedException => SafeProblem.Damaged,
                StrangerException => SafeProblem.NeedPhrase,
                _ => ex.Message,
            };
            if (_problem != problem)
                _log("сейф не поднялся: " + ex);
            _problem = problem;
        }
    }

    private static SafeFileHandle HoldPlace(Stored s)
    {
        var hold = SystemFolders.HoldLink(s.Place, Native.ReadControl);
        if (VaultTake.IsPlainFolder(hold) && (s.PlaceId is null || s.PlaceId == VaultTake.Identity(hold)))
            return hold;
        hold.Dispose();
        throw new StrangerException($"по пути к сейфу другая папка: {s.Place}");
    }

    // Отдать человеку именно свою папку: на её место могли поставить ссылку в чужую.
    private static void GiveBack(Stored s)
    {
        using var hold = HoldPlace(s);
        VaultTake.Share(s.Place, s.UserSid, full: true);
    }

    // Под _gate. Том при этом не трогаем: открытые файлы от ссылки не зависят.
    private void Link(Stored s)
    {
        _link?.Dispose();
        _link = null;
        using var parent = SystemFolders.HoldParent(s.View);
        if (Native.GetFileAttributes(s.View) != Native.InvalidAttributes)
        {
            var ours = IsOurLink(s);
            if (ours)
            {
                if (!Linked(s))
                    SystemFolders.SetLink(s.View, _target!);
            }
            else if (Same(SystemFolders.LinkTarget(s.View) ?? "", _mount))
            {
                // От прошлой версии: перенаправить её может кто угодно.
                SystemFolders.MarkLink(s.View, custom: false);
                if (!SystemFolders.RemoveLink(s.View, _mount))
                    throw new IOException($"Ссылку держит другая программа: {s.View}");
            }
            else
            {
                // Пока нас не было, на этом месте могли создать папку. Не удаляем, отодвигаем.
                var aside = $"{s.View}.foreign-{DateTime.Now:yyyyMMdd-HHmmss}";
                Directory.Move(s.View, aside);
                _log($"сейф: на его месте было чужое, отложено: {aside}");
            }

            if (!ours)
                SystemFolders.CreateOwnLink(s.View, _target!, s.UserSid);
        }
        else
        {
            SystemFolders.CreateOwnLink(s.View, _target!, s.UserSid);
        }

        var link = SystemFolders.HoldLink(s.View, Native.ReadControl);
        if (!Linked(s) || !VaultTake.IsOurs(link))
        {
            link.Dispose();
            throw new IOException($"Ссылка ведёт не туда: {s.View}");
        }

        _link = link;
        PutShortcut(s);
    }

    // Под _gate. Человек видит ярлык, а саму папку прячем: иначе в «Сейфе» лежал бы ещё один «Сейф».
    // Ярлык не лёг, значит, папка остаётся на виду.
    private void PutShortcut(Stored s)
    {
        _shortcutAt = Environment.TickCount64 + ShortcutAgainMs;
        try
        {
            if (_shortcut is null && _signs.Closed.TryGetValue(SafeSigns.LinkName(s.View, s.Russian), out var link))
            {
                using var parent = SystemFolders.HoldParent(s.View);
                var path = SafeShortcut.Choose(s.View, s.Russian);
                _shortcut = SafeShortcut.Place(path, File.ReadAllBytes(link), s.UserSid, _log);
                SafeShortcut.RemoveOthers(s.View, path);
                _shortcutError = null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (_shortcutError != ex.Message)
                _log("сейф: ярлык не создался: " + ex.Message);
            _shortcutError = ex.Message;
        }

        SystemFolders.MarkLink(s.View, custom: true, hidden: _shortcut is not null);
    }

    public void Speak(string sid, bool russian) => _spoken = new(sid, russian);

    // Под _gate. Язык Windows сменился: подписываем сейф заново, сама папка остаётся с прежним именем.
    private void Rename(Stored s)
    {
        if (_spoken is not { } now || now.Sid != s.UserSid || now.Russian == s.Russian || _link is null)
            return;
        SaveQuietly(s with { Russian = now.Russian });
        if (_stored is not { } saved || saved.Russian != now.Russian)
            return;
        var before = _signs.Closed.Keys.ToArray();
        Draw(saved);
        _shortcut?.Dispose();
        _shortcut = null;
        PutShortcut(saved);
        if (_volume?.State == SafeState.Closed && _signs.Closed.Keys.Except(before).Any())
            Swap(before);
        _log($"сейф подписан {(now.Russian ? "по-русски" : "по-английски")}");
    }

    // Под _gate.
    private void Swap(IReadOnlyList<string> before)
    {
        if (_host is not { } host || host.NotifyBegin(1000) < 0)
            return;
        try
        {
            Fsp.Interop.NotifyInfo Tell(string name, Fsp.Interop.NotifyAction action, Fsp.Interop.NotifyFilter filter) => new() { FileName = "\\" + name, Action = action, Filter = filter };
            host.Notify(
            [
                .. before.Except(_signs.Closed.Keys).Select(n => Tell(n, Fsp.Interop.NotifyAction.Removed, Fsp.Interop.NotifyFilter.ChangeFileName)),
                .. _signs.Closed.Keys.Except(before).Select(n => Tell(n, Fsp.Interop.NotifyAction.Added, Fsp.Interop.NotifyFilter.ChangeFileName)),
                Tell(SafeSigns.Icon, Fsp.Interop.NotifyAction.Modified, Fsp.Interop.NotifyFilter.ChangeLastWrite | Fsp.Interop.NotifyFilter.ChangeSize),
            ]);
        }
        finally
        {
            host.NotifyEnd();
        }
    }

    // Том сейчас под своей блокировкой и ждёт нас.
    private void Show(IReadOnlyList<(string Name, bool Folder)> names, bool appeared) => Background.Start(() =>
    {
        lock (_gate)
        {
            if (_host is not { } host || host.NotifyBegin(1000) < 0)
                return;
            try
            {
                Fsp.Interop.NotifyInfo Tell(string name, bool folder, bool added) => new()
                {
                    FileName = "\\" + name,
                    Action = added ? Fsp.Interop.NotifyAction.Added : Fsp.Interop.NotifyAction.Removed,
                    Filter = folder ? Fsp.Interop.NotifyFilter.ChangeDirName : Fsp.Interop.NotifyFilter.ChangeFileName,
                };
                host.Notify(
                [
                    .. names.Select(n => Tell(n.Name, n.Folder, appeared)),
                    .. _signs.Closed.Keys.Except(_signs.Open.Keys).Select(n => Tell(n, false, !appeared)),
                    // Имя прежнее, а содержимое другое: без этого Windows отдавала бы старое из своего кэша.
                    new()
                    {
                        FileName = "\\" + SafeSigns.Icon, Action = Fsp.Interop.NotifyAction.Modified,
                        Filter = Fsp.Interop.NotifyFilter.ChangeLastWrite | Fsp.Interop.NotifyFilter.ChangeSize,
                    },
                ]);
            }
            finally
            {
                host.NotifyEnd();
            }
        }
    }, _log);

    private bool Linked(Stored s) => string.Equals(SystemFolders.LinkTarget(s.View), _target, StringComparison.OrdinalIgnoreCase);

    // Ссылка, созданная нами, пусть и на том, которого уже нет.
    private static bool IsOurLink(Stored s)
    {
        if (SystemFolders.LinkTarget(s.View) is null)
            return false;
        using var link = SystemFolders.HoldLink(s.View, Native.ReadControl);
        return VaultTake.IsOurs(link);
    }

    private void Unlink(Stored s)
    {
        _shortcut?.Dispose();
        _shortcut = null;
        SafeShortcut.RemoveOthers(s.View);
        if (SystemFolders.LinkTarget(s.View) is not { } target || !Same(target, _mount) && !IsOurLink(s))
            return;
        // Папку с отметкой «только чтение» Windows не удаляет, а отметку ставили мы, ради значка.
        SystemFolders.MarkLink(s.View, custom: false);
        if (!SystemFolders.RemoveLink(s.View, target))
            _log($"сейф: ссылка не убралась: {s.View}");
    }

    // Под _gate.
    private void Lower()
    {
        _door = null;
        _link?.Dispose();
        _shortcut?.Dispose();
        _host?.Unmount();
        _host?.Dispose();
        _volume?.Drop();
        _hold?.Dispose();
        (_link, _shortcut, _host, _volume, _hold, _until) = (null, null, null, null, null, null);
    }

    private volatile SafeSigns _signs = new();
    private (string View, bool? Russian)? _drawn;

    private IReadOnlyDictionary<string, string> Signs(SafeState state) => state == SafeState.Open ? _signs.Open : _signs.Closed;

    // Под _gate. Без значка и ярлыка сейф обойдётся: его открывают и из меню у часов.
    private void Draw(Stored s)
    {
        if (_drawn == (s.View, s.Russian))
            return;
        try
        {
            _signs = SafeSigns.Create(Path.GetDirectoryName(_mount)!, OwnWindow, s.View, s.Russian);
            _drawn = (s.View, s.Russian);
        }
        catch (Exception ex)
        {
            _log("значок сейфа не нарисован: " + ex.Message);
        }
    }

    public string? Open(SafeOwner owner, TimeSpan? time)
    {
        lock (_gate)
        {
            if (_stored is not { } s || _stopped)
                return SafeProblem.None;
            if (owner.Sid != s.UserSid)
                return SafeProblem.NotYours;
            if (_volume is null)
                Raise();
            if (_volume is not { } volume)
                return _problem;
            // Уже открыт: PIN ввели ещё раз, значит, отсчёт с начала.
            if (volume.State != SafeState.Open)
            {
                try
                {
                    if (Unwrap(s) is not { } key)
                        return SafeProblem.NeedPhrase;
                    var store = OpenStore(s, key);
                    SaveQuietly(s = s with { OpenedAt = s.OpenedAt ?? _time.GetUtcNow() });
                    volume.Unlock(store);
                    _recheck = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log("сейф не открылся: " + ex);
                    return ex is SafeDamagedException ? SafeProblem.Damaged : ex.Message;
                }
            }

            _door = new(s.UserSid, owner.Session, Identities(s));
            _pinAt = _time.GetTimestamp();
            _limit = time is { } t && t < LongestOpen ? t : LongestOpen;
            _until = time is null ? null : _time.GetUtcNow() + _limit;
            _asked.Clear();
            _log($"сейф открыт {(time is null ? "до блокировки" : $"на {_limit.TotalMinutes:0} мин")}");
            Tell();
            return null;
        }
    }

    private SafeKey? Unwrap(Stored s)
    {
        byte[] raw;
        try
        {
            raw = ProtectedData.Unprotect(s.Key, null, DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException ex)
        {
            _log("сейф: ключ этой Windows не разворачивается: " + ex.Message);
            return null;
        }

        try
        {
            return SafeKey.From(raw);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }
    }

    // Без этих двух файлов сейф не открыть ничем. Пропавшие и битые возвращаем из своей копии.
    private SafeStore OpenStore(Stored s, SafeKey key)
    {
        var file = Path.Combine(s.Place, SafeKey.FileName);
        if (!File.Exists(file) || !SafeKey.IsReadable(File.ReadAllBytes(file)))
            Repair(s, SafeKey.FileName);
        try
        {
            return SafeStore.Open(s.Place, key);
        }
        catch (Exception ex) when (ex is SafeDamagedException or FileNotFoundException && File.Exists(Path.Combine(_copies, SafeKey.ConfigName)))
        {
            Repair(s, SafeKey.ConfigName);
            return SafeStore.Open(s.Place, Unwrap(s) ?? throw new SafeDamagedException("ключ не развернулся"));
        }
    }

    private void Repair(Stored s, string name)
    {
        var (file, copy) = (Path.Combine(s.Place, name), Path.Combine(_copies, name));
        if (!File.Exists(copy))
            return;
        if (File.Exists(file))
            File.Move(file, file + ".damaged", overwrite: true);
        TwinFile.Replace(file, File.ReadAllBytes(copy));
        _log($"сейф: {name} пропал или испорчен, вернул из копии");
    }

    public string? Extend(TimeSpan more)
    {
        lock (_gate)
        {
            if (_volume?.State != SafeState.Open)
                return SafeProblem.None;
            if (_until is null)
                return null;
            if (_limit >= LongestExtended || more <= TimeSpan.Zero)
                return SafeProblem.Limit;
            var longer = _limit + more < LongestExtended ? _limit + more : LongestExtended;
            _until += longer - _limit;
            _limit = longer;
            Tell();
            return null;
        }
    }

    public void Close(string why)
    {
        lock (_gate)
        {
            if (_volume?.State != SafeState.Open)
                return;
            _volume.Lock();
            _until = null;
            _log($"сейф закрывается: {why}" + (_volume.State == SafeState.Closed ? "" : ", ждём открытые файлы"));
            Tell();
        }
    }

    /// <summary>Экран заблокировали, сеанс отключили или из него вышли. null, если это касается всех: компьютер засыпает.</summary>
    public void Left(int? session, string why)
    {
        // Закрытый не ждёт: блокировку может держать приём большого сейфа, а нас зовут перед сном.
        if (_volume?.State == SafeState.Open && _door is { } door && (session is null || door.Session == session))
            Close(why);
    }

    private void Watch()
    {
        if (!_gate.TryEnter())
            return;
        var settle = false;
        try
        {
            if (_stopped || _stored is not { } s)
                return;
            if (_volume is null)
            {
                if (Environment.TickCount64 < _retryAt)
                    return;
                Raise();
                if (_volume is not null)
                    Tell();
                return;
            }

            // Раньше всего остального: сбой со ссылкой или ярлыком не должен оставить сейф открытым.
            if (_volume.State == SafeState.Open && _time.GetElapsedTime(_pinAt) >= _limit)
                Close("время вышло");

            if (!Directory.Exists(s.Place) || (Native.GetFileAttributes(_mount) & (uint)FileAttributes.ReparsePoint) == 0)
            {
                _log("сейф: том или папка с файлами пропали, поднимаю заново");
                Lower();
                Interrupted();
                Raise();
                Tell();
                return;
            }

            if (!Linked(s) && Environment.TickCount64 >= _retryAt)
            {
                try
                {
                    Link(s);
                    _log("сейф: ссылка вела не туда, вернул");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _retryAt = Environment.TickCount64 + RetryMs;
                    _log("сейф: ссылка не возвращается: " + ex.Message);
                }
            }

            Rename(s);
            s = _stored ?? s;
            if (_shortcut is null && _link is not null && Environment.TickCount64 >= _shortcutAt)
                PutShortcut(s);

            if (_volume.Tick() == SafeState.Closed && _stored is { OpenedAt: not null } done)
            {
                var lost = _volume.TakeLost();
                if (lost)
                    _log("сейф: часть записанного не легла на диск, проверю файлы");
                SaveQuietly(done with { OpenedAt = null, CheckSince = lost ? done.CheckSince ?? done.OpenedAt : done.CheckSince });
                _recheck = true;
            }

            // Испорченное удалили: не говорить о нём до самого закрытия сейфа.
            if (!_checking && _stored is { Damaged.Count: > 0 } bad && bad.Damaged.Any(d => !File.Exists(d)) && Directory.Exists(bad.Place))
                _recheck = true;

            if (!_checking && _stored is { } known
                && (_wantAll || Environment.TickCount64 >= _checkAt && (known.CheckSince is not null || _recheck && known.Damaged.Count > 0)))
            {
                var all = _wantAll;
                var round = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                (_checking, _recheck, _wantAll, _all, _round) = (true, false, false, all, round);
                Background.Start(() => Check(known, all, round), _log);
            }

            settle = s.NextPhrase is not null;
            var info = Look();
            if (info.Status == _told && info.Busy.Count == _busy && info.Unreadable == _unreadable && (info.Checking ?? -1) == _toldPercent)
                return;
            if (info.Status == SafeStatus.Closed && _told != SafeStatus.Closed)
                _log("сейф закрыт, ключа в памяти нет");
            Tell();
        }
        finally
        {
            _gate.Exit();
            if (settle)
                SettlePhrase();
        }
    }

    // Из потока тома: ни ждать, ни брать _gate нельзя.
    private bool Allow(int pid, string file, uint access)
    {
        if (_door is not { } door)
            return false;
        using var process = Processes.Open(pid, Native.ProcessQueryLimited);
        // Другие сеансы и службы Windows, вроде индексатора, получают отказ молча.
        if (process.IsInvalid || Processes.ImagePath(process) is not { } path || Processes.UserOf(process) != door.Sid
            || !Native.ProcessIdToSessionId(pid, out var session) || session != door.Session)
            return false;
        if (Same(path, Processes.Explorer))
            return true;
        if (door.Programs.TryGetValue(path, out var program))
        {
            if (program.Check(pid) is not { } rejection)
                return true;
            if (IsTime(path))
                _log($"сейф: {path} не пущена: {rejection.Reason} {rejection.Detail}");
            return false;
        }

        if (!Painters.Contains(path) && IsTime(path))
            Background.Start(() =>
            {
                _log("сейф: просится " + path);
                Knocked?.Invoke(new(path, Signatures.Look(path, TimeSpan.FromSeconds(10)).Publisher, Judge(path, out var _)));
            }, _log);
        return false;
    }

    private bool IsTime(string path)
    {
        var now = Environment.TickCount64;
        if (_asked.TryGetValue(path, out var last) && now - last < AskAgainMs)
            return false;
        _asked[path] = now;
        return true;
    }

    // В закрытый сейф заглянули. Говорим, только если это человек в Проводнике.
    private void Knock(int pid)
    {
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _knockedAt) < KnockAgainMs)
            return;
        if (!Processes.IsExplorer(pid))
            return;
        Interlocked.Exchange(ref _knockedAt, now);
        Background.Start(() => Knocked?.Invoke(new()), _log);
    }

    private static readonly string OwnWindow = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "PawsOff.App.exe"));

    private static Dictionary<string, ProgramIdentity> Identities(Stored s)
    {
        var found = new Dictionary<string, ProgramIdentity>(StringComparer.OrdinalIgnoreCase);
        // Наше окно носит файлы в сейф по просьбе человека. Проверяем его, как любую программу из списка.
        if (File.Exists(OwnWindow))
        {
            found[OwnWindow] = new(OwnWindow, null) { User = s.UserSid };
            found[OwnWindow].GuardedFrom(DateTimeOffset.FromFileTime(0));
        }

        foreach (var p in s.Programs.Where(p => !IsRunner(p.Exe)))
        {
            found[p.Exe] = new(p.Exe, p.Publisher) { User = s.UserSid, Product = p.Product };
            // Запущенную раньше сейфа пускаем: своих данных в нём у неё нет, терять ей нечего.
            found[p.Exe].GuardedFrom(DateTimeOffset.FromFileTime(0));
        }

        return found;
    }

    // shortcut: путь точный, программы из Microsoft Store после обновления спросят разрешение снова. Переделать, если будет надоедать.
    public string? Allow(SafeOwner owner, string exe)
    {
        if (_stored is null)
            return SafeProblem.None;
        if (Judge(exe, out var program) is { } problem)
            return problem;
        lock (_gate)
        {
            if (_stored is not { } s)
                return SafeProblem.None;
            if (owner.Sid != s.UserSid)
                return SafeProblem.NotYours;
            return SavePrograms(s, [.. s.Programs.Where(p => !Same(p.Exe, exe)), program!], "разрешил " + exe);
        }
    }

    // Кроме общего списка: такие в сторожимые папки ходят и по делу, а сейф открыли бы любому сценарию.
    private static readonly HashSet<string> SafeRunners = new(StringComparer.OrdinalIgnoreCase)
    {
        "java.exe", "javaw.exe", "autohotkey.exe", "autoit3.exe", "perl.exe", "ruby.exe", "php.exe", "deno.exe", "bun.exe",
        "dllhost.exe", "prevhost.exe",
    };

    // Миниатюры и предпросмотр Windows рисует в этих двух, и любая программа может подсунуть им свою библиотеку.
    // Приходят они сами, стоит открыть папку с фото: отказываем молча.
    private static readonly HashSet<string> Painters = new(new[] { "dllhost.exe", "prevhost.exe" }
        .SelectMany(n => new[] { Environment.SpecialFolder.System, Environment.SpecialFolder.SystemX86 }.Select(f => Path.Combine(Environment.GetFolderPath(f), n))),
        StringComparer.OrdinalIgnoreCase);

    private static bool IsRunner(string name) => TheftSignsReader.IsRunner(name) || SafeRunners.Contains(Path.GetFileName(name));

    /// <summary>Можно ли пустить такую программу в сейф. Имя файла меняют легко, а то, что внутри под подписью, нет.</summary>
    internal static string? Judge(string exe, out SafeProgram? program)
    {
        program = null;
        if (!Path.IsPathFullyQualified(exe) || exe.StartsWith(@"\\", StringComparison.Ordinal) || !File.Exists(exe))
            return GuardProblem.Unknown;
        if (IsRunner(exe) || WindowsSources.OriginalOf(exe) is { } original && IsRunner(original))
            return SafeProblem.Runner;
        var fixedPlace = WindowsSources.IsProtected(exe) || Signatures.InWindows(exe);
        using (var file = Native.CreateFile(exe, Native.GenericRead, Native.ShareRead | Native.ShareDelete, IntPtr.Zero, Native.OpenExisting, 0, IntPtr.Zero))
        {
            if (file.IsInvalid)
                return GuardProblem.Unknown;
            var signed = Signatures.Embedded(file, exe, out var publisher) == 0 && publisher is not null;
            if (!signed && !fixedPlace)
                return SafeProblem.Unsigned;
            program = new(exe, signed ? publisher : null, signed ? WindowsSources.ProductOf(exe) : null);
            return null;
        }
    }

    public string? Forbid(string exe)
    {
        lock (_gate)
            return _stored is { } s ? SavePrograms(s, [.. s.Programs.Where(p => !Same(p.Exe, exe))], "убрал " + exe) : SafeProblem.None;
    }

    private string? SavePrograms(Stored s, IReadOnlyList<SafeProgram> programs, string what)
    {
        try
        {
            Save(s with { Programs = programs });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log("сейф: список программ не записался: " + ex.Message);
            return GuardProblem.NotSaved;
        }

        if (_door is { } door)
            _door = door with { Programs = Identities(_stored!) };
        _asked.Clear();
        _log("сейф: " + what);
        Tell();
        return null;
    }

    /// <summary>
    /// Завернуть сейф новой фразой, пока она ещё не действует. Старая обёртка остаётся: какая из двух нужна, решит
    /// <see cref="SettlePhrase"/>, когда смена дойдёт до конца или сорвётся.
    /// </summary>
    /// <returns>false: сейф завернуть не вышло, и менять фразу нельзя.</returns>
    public bool PreparePhrase(string phrase)
    {
        lock (_gate)
        {
            if (_stored is not { } s)
                return true;
            try
            {
                using var key = Unwrap(s);
                // Папку, которую не держим, могли подменить: писать в неё нельзя.
                if (key is null || _hold is null)
                    return false;
                var wrapped = key.Lock(phrase);
                using (var back = SafeKey.Unlock(wrapped, phrase))
                {
                    if (back is null || !back.Whole.SequenceEqual(key.Whole))
                        return false;
                }

                foreach (var folder in new[] { _copies, s.Place })
                    TwinFile.Replace(Path.Combine(folder, NewKey), wrapped);
                Save(s with { NextPhrase = RecoveryKey.Hash(phrase) });
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log("сейф не завернулся новой фразой: " + ex.Message);
                return false;
            }
        }
    }

    /// <summary>Довести смену фразы до конца или отменить. Не звать под блокировкой PIN: она понадобится нам.</summary>
    public void SettlePhrase()
    {
        byte[]? next, now;
        lock (_gate)
            (next, now) = (_stored?.NextPhrase, _stored?.Phrase);
        if (now is null)
            return;
        var accepted = next is not null && _isCurrentPhrase(next);
        var other = !accepted && !_isCurrentPhrase(now);
        lock (_gate)
        {
            if (_stored is not { } s || s.NextPhrase != next)
                return;
            var changed = _otherPhrase != other;
            _otherPhrase = other;
            try
            {
                if (next is not null && _hold is not null)
                {
                    // Из сейфа новая обёртка пропала, а своя копия цела.
                    var (here, copy) = (Path.Combine(s.Place, NewKey), Path.Combine(_copies, NewKey));
                    if (accepted && !File.Exists(here) && File.Exists(copy))
                        TwinFile.Replace(here, File.ReadAllBytes(copy));
                    // Сначала сейф, потом своя копия: пока копия новой обёртки жива, оборванное доделаем.
                    foreach (var folder in new[] { s.Place, _copies })
                    {
                        var fresh = Path.Combine(folder, NewKey);
                        if (!accepted)
                            File.Delete(fresh);
                        else if (File.Exists(fresh))
                            File.Move(fresh, Path.Combine(folder, SafeKey.FileName), overwrite: true);
                    }

                    Save(s with { Phrase = accepted ? next : s.Phrase, NextPhrase = null });
                    _log(accepted ? "сейф завёрнут новой фразой" : "смена фразы сорвалась, у сейфа прежняя");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log("сейф: смена фразы не доведена, повторю: " + ex.Message);
            }

            if (changed)
                Tell();
        }
    }

    public string? Forget(SafeOwner owner, string phrase)
    {
        lock (_gate)
        {
            if (_stored is not { } s)
                return SafeProblem.None;
            if (owner.Sid != s.UserSid)
                return SafeProblem.NotYours;
            var file = Path.Combine(s.Place, SafeKey.FileName);
            var here = File.Exists(file);
            try
            {
                using (var key = SafeKey.Unlock(File.ReadAllBytes(here ? file : Path.Combine(_copies, SafeKey.FileName)),
                    RecoveryKey.IsWellFormed(phrase) ? RecoveryKey.Format(phrase) : phrase))
                {
                    if (key is null)
                        return SafeProblem.WrongPhrase;
                }

                Close("сейф убирают");
                if (_volume is { State: not SafeState.Closed })
                    return SafeProblem.Busy;
                DropCheck();
                _round?.Cancel();
                Lower();
                Unlink(s);
                if (here)
                    GiveBack(s);
                DropRecord();
                _stored = null;
                _checkProblem = null;
                _log($"сейф больше не наш, файлы зашифрованы и лежат в {s.Place}");
                // Диска с сейфом нет, и наша обёртка могла остаться единственной.
                if (here)
                    Directory.Delete(_copies, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log("сейф не отпущен: " + ex);
                return ex is SafeDamagedException ? SafeProblem.Damaged : GuardProblem.NotSaved;
            }
            finally
            {
                Tell();
            }

            return null;
        }
    }

    public string? RemoveEmpty(SafeOwner owner)
    {
        lock (_gate)
        {
            if (_stored is not { } s)
                return SafeProblem.None;
            if (owner.Sid != s.UserSid)
                return SafeProblem.NotYours;
            // Папку, которую не держим, могли подменить: стирать в ней нельзя.
            if (_volume is null)
                return _problem ?? GuardProblem.Unknown;
            try
            {
                if (Unwrap(s) is not { } key)
                    return SafeProblem.NeedPhrase;
                Close("файлы забрали, сейф убирают");
                if (_volume is { State: not SafeState.Closed })
                {
                    key.Dispose();
                    return SafeProblem.Busy;
                }

                using (var store = SafeStore.Open(s.Place, key))
                {
                    if (!store.IsEmpty())
                        return SafeProblem.HasFiles;
                }

                DropCheck();
                _round?.Cancel();
                using (HoldPlace(s))
                {
                    Lower();
                    Unlink(s);
                    DropRecord();
                    (_stored, _checkProblem, _damaged) = (null, null, []);
                    _log("сейф пуст, стираю");
                    try
                    {
                        SafeStore.Erase(s.Place);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _log("пустой сейф стёрся не весь: " + ex.Message);
                    }
                }

                Directory.Delete(_copies, recursive: true);
                // Осталось чужое или недостёртое: папку не трогаем, только возвращаем человеку права.
                if (Directory.EnumerateFileSystemEntries(s.Place).Any())
                    GiveBack(s);
                else
                    Directory.Delete(s.Place);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log("пустой сейф не стёрся: " + ex);
                // Запись уже убрана: от сейфа остались только пустые папки.
                return _stored is null ? null : ex is SafeDamagedException ? SafeProblem.Damaged : GuardProblem.NotSaved;
            }
            finally
            {
                Tell();
            }

            return null;
        }
    }

    /// <summary>Аварийный выход: папка остаётся зашифрованной, человек получает на неё все права, запись о сейфе хранится.</summary>
    /// <returns>Где лежит сейф и что не вышло; null, если сейфа нет.</returns>
    public (string Place, IReadOnlyList<RecoveryProblem> Problems)? Leave()
    {
        lock (_gate)
        {
            _stopped = true;
            _stop.Cancel();
            // В режиме восстановления сейф не поднимали и запись о нём ещё не читали.
            if ((_stored ??= Load()) is not { } s)
                return null;
            var problems = new List<RecoveryProblem>();
            var raised = _volume is not null;
            var cut = LetWrite(LeaveMs);
            problems.AddRange(cut.Select(f => new RecoveryProblem(RecoveryTrouble.SafeCut, f)));
            // Недописанное найдёт проверка, если охрану включат снова.
            var volume = _volume;
            Lower();
            var written = raised && cut.Count == 0 && !Unsure(volume!);
            try
            {
                Unlink(s);
                Save(s with { Released = true, OpenedAt = written ? null : s.OpenedAt });
                if (Directory.Exists(s.Place))
                    GiveBack(s);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                problems.Add(new(RecoveryTrouble.SafeRights, s.Place, Detail: ex.Message));
            }

            // Окно уберёт ссылку из левой панели, пока его не закрыли.
            _telling = _telling.ContinueWith(_ => Background.Run(() => Changed?.Invoke(SafeInfo.None), _log), TaskScheduler.Default);
            _telling.Wait(TimeSpan.FromSeconds(1));
            return (s.Place, problems);
        }
    }

    private static bool Unsure(SafeVolume volume) => volume.TakeLost() || volume.HasLate;

    // Под _gate. Закрывается, но начатое даём дописать. Между файлами одного копирования проходят доли секунды.
    // Возвращает то, что дописать не успели.
    private IReadOnlyList<string> LetWrite(long ms)
    {
        if (_volume is not { } volume)
            return [];
        volume.Lock();
        for (var until = Environment.TickCount64 + ms; Environment.TickCount64 < until && volume.Tick(TimeSpan.FromSeconds(1)) != SafeState.Closed && volume.HasTenants;)
            Thread.Sleep(50);
        var cut = volume.Writing;
        // Иначе снятие тома ещё долго принимало бы их записи.
        if (cut.Count > 0)
            volume.Drop();
        return cut;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _stopped = true;
            _stop.Cancel();
            _watch?.Dispose();
            // Перезапуск и обновление: службу долго не задерживаем. После аварийного выхода тома уже нет, и отметку не трогаем.
            var volume = _volume;
            var written = volume is not null && LetWrite(StopMs).Count == 0;
            Lower();
            written = written && !Unsure(volume!);
            // Кто-то не дописал: отметку оставляем, и следующий запуск проверит.
            if (written && _stored is { OpenedAt: not null } s)
                SaveQuietly(s with { OpenedAt = null });
        }
    }
}
