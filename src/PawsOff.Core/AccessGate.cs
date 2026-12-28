using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PawsOff.Core;

public enum PinOutcome { Ok, Wrong, Locked, NotSet, BadFormat, Unavailable, Expired, HelloRefused, HelloGone, HelloBusy }

/// <summary>Есть ли согласие человека. Stale: было, но время вышло или его уже потратили.</summary>
public enum Consent { Given, Stale, None }

/// <param name="RecoveryKey">Только в ответ на просьбу создать ключ: больше он нигде не появляется.</param>
public sealed record PinResult(PinOutcome Outcome, int AttemptsLeft = 0, int RetrySeconds = 0, string? RecoveryKey = null);

/// <summary>Что уже настроено. Самих PIN и ключа здесь нет.</summary>
public sealed record AccessState(bool HasPin, bool HasRecoveryKey);

/// <summary>Что о PIN знает служба. За этим стоит страж, в демонстрации сам <see cref="AccessGate"/>.</summary>
public interface IAccess
{
    AccessState State { get; }

    /// <summary>Для журнала сторожа. Обработчик не должен ждать.</summary>
    event Action<SelfEventKind>? Happened;

    /// <summary>PIN или ключ задали, или о них наконец стало известно.</summary>
    event Action<AccessState>? StateChanged { add { } remove { } }

    /// <summary>Согласился ли на это человек, введя PIN.</summary>
    bool IsAllowed(PinAction action);
}

/// <summary>
/// PIN и ключ восстановления. Проверяет их только страж, хранит в папке, открытой одной SYSTEM.
/// Попытки записываются на диск до проверки: перезапуск службы новых попыток не даёт.
/// shortcut: PBKDF2 вместо Argon2id, которого нет в .NET; короткий PIN от перебора защищает закрытая
/// папка и счётчик попыток. Пересмотреть, если файл начнёт покидать эту папку.
/// </summary>
public sealed class AccessGate : IAccess, IDisposable
{
    public const int MaxAttempts = 3;
    public const int MinPin = 4, MaxPin = 8;

    /// <summary>
    /// Каждые три ошибки подряд ждать дольше, верный PIN всё обнуляет. С одной паузой в 15 минут четыре цифры
    /// перебирались бы за месяц, так на это уйдут годы. Забывшему PIN остаётся ключ восстановления.
    /// </summary>
    public static readonly IReadOnlyList<TimeSpan> Pauses = [TimeSpan.FromMinutes(15), TimeSpan.FromHours(1), TimeSpan.FromHours(4), TimeSpan.FromHours(8)];
    private const int DefaultIterations = 600_000;

    private sealed record Stored
    {
        public byte[]? PinSalt { get; init; }
        public byte[]? PinHash { get; init; }
        public int Iterations { get; init; }
        public int Failures { get; init; }
        /// <summary>Сколько пауз было подряд, без верного PIN между ними.</summary>
        public int Locks { get; init; }
        public DateTimeOffset? LockedUntil { get; init; }
        public byte[]? RecoveryHash { get; init; }
        public int? Mark { get; init; }
        /// <summary>Открытые ключи Windows Hello по SID: у каждого человека на этом компьютере Hello свой.</summary>
        public IReadOnlyDictionary<string, byte[]>? Hello { get; init; }
    }

    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly int _iterations;
    private readonly Lock _gate = new();
    private readonly bool _broken;
    private Stored _stored = new();
    private string? _pendingKey;
    private Stored? _pendingPin;
    private readonly bool _hold;

    /// <summary>Столько служба может выполнять то, на что человек согласился.</summary>
    public static readonly TimeSpan PermitHolds = TimeSpan.FromSeconds(30);
    // Об этих ещё помним: опоздавшая служба не взломщик.
    private static readonly TimeSpan StaleHolds = TimeSpan.FromMinutes(5);
    // Время по часам, которые нельзя перевести.
    private readonly List<(PinAction Action, long At)> _permits = [], _stale = [];
    private readonly long _startedAt;
    private (long At, TimeSpan Pause)? _lock;
    private const string Copy = ".bak";
    private FileStream? _held;

    /// <summary>Для журнала сторожа. Вызывается под блокировкой: обработчик не должен ждать.</summary>
    public event Action<SelfEventKind>? Happened;

    /// <param name="hold">Держать файл открытым, чтобы его не удалили и не подменили.</param>
    public AccessGate(string path, TimeProvider? time = null, int iterations = DefaultIterations, bool hold = false)
    {
        _hold = hold;
        _path = path;
        _time = time ?? TimeProvider.System;
        _iterations = iterations;
        _startedAt = _time.GetTimestamp();
        // Не «PIN не задан»: иначе достаточно испортить файл, чтобы придумать свой.
        if (File.Exists(path) || File.Exists(path + Copy))
            _broken = (Read(path) ?? Read(path + Copy)) is not { } stored || (_stored = stored) is null;
        if (!_broken && File.Exists(path) && !File.Exists(path + Copy))
            KeepCopy();

        Hold();
    }

    private static Stored? Read(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<Stored>(File.ReadAllBytes(path));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void Hold()
    {
        try
        {
            if (_hold && File.Exists(_path))
                _held = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Не вышло: остаются права на папку.
        }
    }

    public AccessState State
    {
        get
        {
            lock (_gate)
                return new(_broken || _stored.PinHash is not null, _stored.RecoveryHash is not null);
        }
    }

    /// <summary>
    /// Личная метка: её видно в каждом нашем окне с PIN, а поддельное окно её не знает. Говорим только проверенному окну.
    /// null: файл испорчен или не записался.
    /// </summary>
    public int? Mark
    {
        get
        {
            lock (_gate)
            {
                if (!_broken && _stored.Mark is null)
                    Save(_stored with { Mark = RandomNumberGenerator.GetInt32(PinMark.Count) });
                return _broken ? null : _stored.Mark;
            }
        }
    }

    public static bool IsValidPin(string pin) => pin.Length is >= MinPin and <= MaxPin && pin.All(char.IsAsciiDigit);

    // Самые частые PIN, кроме одинаковых цифр и цифр подряд.
    private static readonly HashSet<string> Popular =
        ["1212", "1313", "1010", "1122", "6969", "2580", "0852", "121212", "123123", "112233", "123321", "147258", "159753", "11223344", "12341234"];

    /// <summary>
    /// PIN, который угадают с первых попыток: 1111, 1234, 8765 и самые частые. Строже нельзя: годы и
    /// другие удобные числа человек вправе взять. Проверяем только новый PIN.
    /// </summary>
    public static bool IsWeakPin(string pin)
    {
        var step = (pin[1] - pin[0] + 10) % 10;
        // 7890 и 3210 тоже подряд: на клавиатуре за девяткой идёт ноль.
        return step is 0 or 1 or 9 && Enumerable.Range(1, pin.Length - 1).All(n => (pin[n] - pin[n - 1] + 10) % 10 == step)
            || Popular.Contains(pin);
    }

    /// <summary>
    /// Первый PIN приходит вместе с ключом и начинает действовать, только когда ключ ввели обратно:
    /// иначе забытый PIN было бы нечем сбросить.
    /// </summary>
    public PinResult SetPin(string? oldPin, string newPin)
    {
        lock (_gate)
        {
            if (_broken)
                return new(PinOutcome.Unavailable);
            if (!IsValidPin(newPin) || IsWeakPin(newPin))
                return new(PinOutcome.BadFormat);
            if (_stored.PinHash is not null && Check(oldPin ?? "") is { Outcome: not PinOutcome.Ok } refused)
                return refused;
            var salt = RandomNumberGenerator.GetBytes(16);
            var changed = _stored with { PinSalt = salt, PinHash = Hash(newPin, salt, _iterations), Iterations = _iterations, Failures = 0, Locks = 0, LockedUntil = null };
            if (_stored.PinHash is null)
            {
                _pendingPin = changed;
                _pendingKey = RecoveryKey.Create();
                return new(PinOutcome.Ok, RecoveryKey: _pendingKey);
            }

            if (!Save(changed))
                return new(PinOutcome.Unavailable);
            Happened?.Invoke(SelfEventKind.PinChanged);
            return new(PinOutcome.Ok);
        }
    }

    public PinResult Check(string pin)
    {
        lock (_gate)
        {
            if (_broken)
                return new(PinOutcome.Unavailable);
            if (_stored is not { PinHash: { } hash, PinSalt: { } salt })
                return new(PinOutcome.NotSet);

            var now = _time.GetUtcNow();
            // Перевод часов вперёд паузу не снимает, пока страж работает.
            var rest = _lock is { } held ? held.Pause - _time.GetElapsedTime(held.At) : TimeSpan.Zero;
            if (_stored.LockedUntil is { } until && (until > now || rest > TimeSpan.Zero))
            {
                // Часы перевели назад: ждать дольше обычной паузы не заставляем.
                var longest = PauseAfter(_stored.Locks);
                var left = until - now > longest ? longest : until - now;
                left = left > rest ? left : rest;
                return new(PinOutcome.Locked, 0, (int)Math.Ceiling(left.TotalSeconds));
            }

            var failures = (_stored.LockedUntil is null ? _stored.Failures : 0) + 1;
            var last = failures >= MaxAttempts;
            var locks = last ? _stored.Locks + 1 : _stored.Locks;
            var pause = PauseAfter(locks);
            if (!Save(_stored with { Failures = failures, Locks = locks, LockedUntil = last ? now + pause : null }))
                return new(PinOutcome.Unavailable);
            _lock = last ? (_time.GetTimestamp(), pause) : null;
            if (!CryptographicOperations.FixedTimeEquals(hash, Hash(pin, salt, _stored.Iterations)))
            {
                Happened?.Invoke(last ? SelfEventKind.PinLocked : SelfEventKind.WrongPin);
                return last ? new(PinOutcome.Locked, 0, (int)pause.TotalSeconds) : new(PinOutcome.Wrong, MaxAttempts - failures);
            }

            _lock = null;
            return Save(_stored with { Failures = 0, Locks = 0, LockedUntil = null }) ? new(PinOutcome.Ok) : new(PinOutcome.Unavailable);
        }
    }

    public bool HasHello(string sid)
    {
        lock (_gate)
            return !_broken && _stored.Hello?.ContainsKey(sid) == true;
    }

    /// <param name="key">SubjectPublicKeyInfo. null: больше не принимать Hello. PIN остаётся в обоих случаях.</param>
    public bool SetHello(string sid, byte[]? key)
    {
        lock (_gate)
        {
            if (_broken || _stored.PinHash is null || key is not null && !IsStrong(key))
                return false;
            var had = _stored.Hello?.ContainsKey(sid) == true;
            if (key is null && !had)
                return true;
            var keys = new Dictionary<string, byte[]>(_stored.Hello ?? new Dictionary<string, byte[]>());
            if (key is null)
                keys.Remove(sid);
            else
                keys[sid] = key;
            if (!Save(_stored with { Hello = keys }))
                return false;
            Happened?.Invoke(key is null ? SelfEventKind.HelloOff : SelfEventKind.HelloOn);
            return true;
        }
    }

    /// <summary>Подпись подбирать бессмысленно, поэтому попыток не считаем и паузу после неверных PIN не трогаем.</summary>
    public bool CheckHello(string sid, byte[] data, byte[] signature)
    {
        lock (_gate)
        {
            if (_broken || _stored.Hello?.GetValueOrDefault(sid) is not { } key)
                return false;
            try
            {
                using var rsa = RSA.Create();
                rsa.ImportSubjectPublicKeyInfo(key, out _);
                return rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            }
            catch (CryptographicException)
            {
                return false;
            }
        }
    }

    private static bool IsStrong(byte[] key)
    {
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportSubjectPublicKeyInfo(key, out var read);
            return read == key.Length && rsa.KeySize >= 2048;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>Верный PIN разрешает только это действие.</summary>
    /// <param name="hello">Чем кончилась проверка Windows Hello; null, если подтверждали PIN.</param>
    public PinResult Allow(PinAction action, string pin, PinResult? hello = null)
    {
        lock (_gate)
        {
            var result = hello ?? Check(pin);
            if (result.Outcome == PinOutcome.Ok)
                _permits.Add((action, _time.GetTimestamp()));
            return result;
        }
    }

    public bool IsAllowed(PinAction action) => Ask(action) == Consent.Given;

    public Consent Ask(PinAction action)
    {
        lock (_gate)
        {
            _stale.AddRange(_permits.Where(p => _time.GetElapsedTime(p.At) >= PermitHolds));
            _permits.RemoveAll(p => _time.GetElapsedTime(p.At) >= PermitHolds);
            _stale.RemoveAll(p => _time.GetElapsedTime(p.At) >= StaleHolds);
            if (_permits.Any(p => p.Action.Covers(action)))
                return Consent.Given;
            // Согласия живут в памяти: сразу после запуска о прошлых мы не знаем.
            return _stale.Any(p => p.Action.Covers(action)) || _time.GetElapsedTime(_startedAt) < PermitHolds ? Consent.Stale : Consent.None;
        }
    }

    /// <summary>Воспользоваться согласием: второй раз оно не сработает.</summary>
    public Consent Spend(PinAction action)
    {
        lock (_gate)
        {
            if (Ask(action) is not Consent.Given and var refused)
                return refused;
            var i = _permits.FindIndex(p => p.Action.Covers(action));
            _stale.Add(_permits[i]);
            _permits.RemoveAt(i);
            return Consent.Given;
        }
    }

    private static TimeSpan PauseAfter(int locks) => Pauses[Math.Clamp(locks, 1, Pauses.Count) - 1];

    /// <summary>Новый ключ. Старый действует, пока этот не введут обратно.</summary>
    public PinResult NewRecoveryKey(string pin, PinResult? hello = null)
    {
        lock (_gate)
        {
            var result = hello ?? Check(pin);
            if (result.Outcome != PinOutcome.Ok)
                return result;
            _pendingPin = null;
            _pendingKey = RecoveryKey.Create();
            return result with { RecoveryKey = _pendingKey };
        }
    }

    public PinResult ConfirmRecoveryKey(string key)
    {
        lock (_gate)
        {
            if (_pendingKey is null)
                return new(PinOutcome.NotSet);
            if (RecoveryKey.Normalize(key) != RecoveryKey.Normalize(_pendingKey))
                return new(PinOutcome.Wrong, MaxAttempts);
            if (KeyChanging?.Invoke(_pendingKey) == false || !Save((_pendingPin ?? _stored) with { RecoveryHash = RecoveryKey.Hash(_pendingKey) }))
                return new(PinOutcome.Unavailable);
            var first = _pendingPin is not null;
            _pendingKey = null;
            _pendingPin = null;
            Happened?.Invoke(first ? SelfEventKind.PinSet : SelfEventKind.KeyChanged);
            return new(PinOutcome.Ok);
        }
    }

    /// <summary>Завернуть сейф новой фразой до того, как она начнёт действовать. false: фраза останется прежней.</summary>
    public Func<string, bool>? KeyChanging { get; set; }

    /// <summary>Этой ли фразе принадлежит хеш. В журнал ничего не пишет.</summary>
    public bool IsCurrentKey(byte[] hash)
    {
        lock (_gate)
            return _stored.RecoveryHash is { } known && CryptographicOperations.FixedTimeEquals(known, hash);
    }

    public bool CheckRecoveryKey(string key)
    {
        lock (_gate)
        {
            var right = _stored.RecoveryHash is { } hash && RecoveryKey.IsWellFormed(key)
                && CryptographicOperations.FixedTimeEquals(hash, RecoveryKey.Hash(key));
            if (!right)
                Happened?.Invoke(SelfEventKind.WrongKey);
            return right;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _held?.Dispose();
            _held = null;
        }
    }

    private static byte[] Hash(string pin, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(pin, salt, iterations, HashAlgorithmName.SHA512, 32);

    // Обрыв питания испортит не больше одного из двух.
    private void KeepCopy()
    {
        try
        {
            File.Copy(_path, _path + ".tmp", overwrite: true);
            File.Move(_path + ".tmp", _path + Copy, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Главный файл записан, копию обновит следующая запись.
        }
    }

    private bool Save(Stored value)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            using (var stream = new FileStream(_path + ".tmp", FileMode.Create, FileAccess.Write))
            {
                stream.Write(JsonSerializer.SerializeToUtf8Bytes(value));
                stream.Flush(flushToDisk: true);
            }

            _held?.Dispose();
            _held = null;
            File.Move(_path + ".tmp", _path, overwrite: true);
            Hold();
            _stored = value;
            KeepCopy();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (_held is null)
                Hold();
            return false;
        }
    }
}

/// <summary>
/// Ключ восстановления: 128 случайных бит и 12 бит проверки от опечаток, 7 групп по 4 знака.
/// Букв I, L, O и U в алфавите нет, чтобы их не путать; I, L и O при вводе понимаем как 1 и 0.
/// </summary>
public static class RecoveryKey
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int Groups = 7, GroupSize = 4;
    /// <summary>Знаков без дефисов.</summary>
    public const int Length = Groups * GroupSize;

    public static string Create()
    {
        var secret = RandomNumberGenerator.GetBytes(16);
        var check = SHA256.HashData(secret);
        byte[] bytes = [.. secret, check[0], (byte)(check[1] & 0xF0)];
        var text = new StringBuilder();
        for (var i = 0; i < Length; i++)
        {
            if (i > 0 && i % GroupSize == 0)
                text.Append('-');
            var value = 0;
            for (var bit = i * 5; bit < i * 5 + 5; bit++)
                value = value << 1 | bytes[bit / 8] >> 7 - bit % 8 & 1;
            text.Append(Alphabet[value]);
        }

        return text.ToString();
    }

    /// <summary>Как мы его показываем: группы через дефис. Таким он служит паролем сейфа.</summary>
    public static string Format(string text) => string.Join('-', Normalize(text).Chunk(GroupSize).Select(g => new string(g)));

    /// <summary>
    /// Оставляем только буквы и цифры: при копировании к ключу прилипают пробелы, переносы, кавычки и
    /// невидимые знаки. Чужие буквы не выбрасываем, это уже опечатка, а не мусор.
    /// </summary>
    public static string Normalize(string text) => string.Concat(text.ToUpperInvariant()
        .Where(char.IsLetterOrDigit)
        .Select(c => c switch { 'O' => '0', 'I' or 'L' => '1', _ => c }));

    public static bool IsWellFormed(string text)
    {
        var key = Normalize(text);
        if (key.Length != Length || !key.All(Alphabet.Contains))
            return false;
        var bytes = Decode(key);
        var check = SHA256.HashData(bytes.AsSpan(0, 16));
        return bytes[16] == check[0] && bytes[17] == (check[1] & 0xF0);
    }

    // Ключ случайный и длинный, перебирать его бессмысленно, поэтому хватает быстрого хеша без соли.
    public static byte[] Hash(string key) => SHA256.HashData(Encoding.ASCII.GetBytes(Normalize(key)));

    private static byte[] Decode(string key)
    {
        var bytes = new byte[18];
        for (var bit = 0; bit < Length * 5; bit++)
        {
            if ((Alphabet.IndexOf(key[bit / 5]) >> 4 - bit % 5 & 1) != 0)
                bytes[bit / 8] |= (byte)(0x80 >> bit % 8);
        }

        return bytes;
    }
}
