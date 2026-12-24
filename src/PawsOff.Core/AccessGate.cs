using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PawsOff.Core;

public enum PinOutcome { Ok, Wrong, Locked, NotSet, BadFormat, Unavailable }

/// <param name="RecoveryKey">Только в ответ на просьбу создать ключ: больше он нигде не появляется.</param>
public sealed record PinResult(PinOutcome Outcome, int AttemptsLeft = 0, int RetrySeconds = 0, string? RecoveryKey = null);

/// <summary>Что уже настроено. Самих PIN и ключа здесь нет.</summary>
public sealed record AccessState(bool HasPin, bool HasRecoveryKey);

/// <summary>
/// PIN и ключ восстановления. Проверяет их только служба, хранит в папке, открытой одной SYSTEM.
/// Попытки записываются на диск до проверки: перезапуск службы новых попыток не даёт.
/// shortcut: PBKDF2 вместо Argon2id, которого нет в .NET; короткий PIN от перебора защищает закрытая
/// папка и счётчик попыток. Пересмотреть, если файл начнёт покидать эту папку.
/// </summary>
public sealed class AccessGate : IDisposable
{
    public const int MaxAttempts = 3;
    public const int MinPin = 4, MaxPin = 8;
    public static readonly TimeSpan Pause = TimeSpan.FromMinutes(15);
    private const int DefaultIterations = 600_000;

    private sealed record Stored
    {
        public byte[]? PinSalt { get; init; }
        public byte[]? PinHash { get; init; }
        public int Iterations { get; init; }
        public int Failures { get; init; }
        public DateTimeOffset? LockedUntil { get; init; }
        public byte[]? RecoveryHash { get; init; }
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
        try
        {
            if (File.Exists(path))
                _stored = JsonSerializer.Deserialize<Stored>(File.ReadAllBytes(path)) ?? throw new JsonException();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // Не «PIN не задан»: иначе достаточно испортить файл, чтобы придумать свой.
            _broken = true;
        }

        Hold();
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

    public static bool IsValidPin(string pin) => pin.Length is >= MinPin and <= MaxPin && pin.All(char.IsAsciiDigit);

    // Столбцы и углы клавиатуры и другие PIN, которые люди берут чаще всего и правила ниже не ловят.
    private static readonly HashSet<string> Popular =
        ["2580", "0852", "1478", "3698", "1470", "1397", "7913", "1122", "2211", "1221", "2112", "1112", "1123", "1004", "4200", "6969",
         "112233", "332211", "147258", "258456", "159753", "159357", "789456", "456123", "123654", "123321", "11223344", "14725836", "14789632"];

    /// <summary>
    /// PIN, который угадают с первых попыток: 1111, 1234, 2468, 1212, год рождения и другие ходовые.
    /// Проверяем только новый PIN.
    /// </summary>
    public static bool IsWeakPin(string pin)
    {
        // Шаг между цифрами один и тот же: 1111, 1234, 8765, 2468, 7890.
        var step = (pin[1] - pin[0] + 10) % 10;
        if (Enumerable.Range(1, pin.Length - 1).All(i => (pin[i] - pin[i - 1] + 10) % 10 == step))
            return true;
        // Повтор куска: 1212, 123123.
        if (Enumerable.Range(1, pin.Length / 2).Any(n => pin.Length % n == 0 && Enumerable.Range(n, pin.Length - n).All(i => pin[i] == pin[i - n])))
            return true;
        return pin.Length == 4 && (pin.StartsWith("19", StringComparison.Ordinal) || pin.StartsWith("20", StringComparison.Ordinal))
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
            var changed = _stored with { PinSalt = salt, PinHash = Hash(newPin, salt, _iterations), Iterations = _iterations, Failures = 0, LockedUntil = null };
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
            if (_stored.LockedUntil is { } until && until > now)
            {
                // Часы перевели назад: ждать дольше обычной паузы не заставляем.
                var left = until - now > Pause ? Pause : until - now;
                return new(PinOutcome.Locked, 0, (int)Math.Ceiling(left.TotalSeconds));
            }

            var failures = (_stored.LockedUntil is null ? _stored.Failures : 0) + 1;
            var last = failures >= MaxAttempts;
            if (!Save(_stored with { Failures = failures, LockedUntil = last ? now + Pause : null }))
                return new(PinOutcome.Unavailable);
            if (!CryptographicOperations.FixedTimeEquals(hash, Hash(pin, salt, _stored.Iterations)))
            {
                Happened?.Invoke(last ? SelfEventKind.PinLocked : SelfEventKind.WrongPin);
                return last ? new(PinOutcome.Locked, 0, (int)Pause.TotalSeconds) : new(PinOutcome.Wrong, MaxAttempts - failures);
            }

            return Save(_stored with { Failures = 0, LockedUntil = null }) ? new(PinOutcome.Ok) : new(PinOutcome.Unavailable);
        }
    }

    /// <summary>Новый ключ. Старый действует, пока этот не введут обратно.</summary>
    public PinResult NewRecoveryKey(string pin)
    {
        lock (_gate)
        {
            var result = Check(pin);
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
            if (!Save((_pendingPin ?? _stored) with { RecoveryHash = RecoveryKey.Hash(_pendingKey) }))
                return new(PinOutcome.Unavailable);
            var first = _pendingPin is not null;
            _pendingKey = null;
            _pendingPin = null;
            Happened?.Invoke(first ? SelfEventKind.PinSet : SelfEventKind.KeyChanged);
            return new(PinOutcome.Ok);
        }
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
    private const int Groups = 7, GroupSize = 4, Length = Groups * GroupSize;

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
    internal static byte[] Hash(string key) => SHA256.HashData(Encoding.ASCII.GetBytes(Normalize(key)));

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
