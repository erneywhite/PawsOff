using System.Buffers.Binary;
using System.Buffers.Text;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PawsOff.Core.Safe;

/// <summary>Сейф испорчен или не наш. Отличаем от неверной фразы: человеку надо сказать разное.</summary>
public sealed class SafeDamagedException(string message) : IOException(message);

/// <summary>
/// Главный ключ сейфа: 64 случайных байта, половина для содержимого, половина для имён. Человек его не видит. На диске
/// он лежит завёрнутым во фразу восстановления, в файле masterkey.cryptomator, поэтому сейф открывает и сам Cryptomator:
/// паролем там служит та же фраза с дефисами.
/// </summary>
public sealed class SafeKey : IDisposable
{
    public const string FileName = "masterkey.cryptomator", ConfigName = "vault.cryptomator";
    private const int Half = 32, Version = 999, Cost = 1 << 15, BlockSize = 8;

    // Закреплён, чтобы сборщик мусора не оставил копий при переезде.
    private readonly byte[] _raw = GC.AllocateUninitializedArray<byte>(Half * 2, pinned: true);
    private bool _disposed;

    private SafeKey()
    {
    }

    public static SafeKey Create()
    {
        var key = new SafeKey();
        RandomNumberGenerator.Fill(key._raw);
        return key;
    }

    /// <summary>Ключ из обёртки этой машины.</summary>
    public static SafeKey From(ReadOnlySpan<byte> raw)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(raw.Length, Half * 2);
        var key = new SafeKey();
        raw.CopyTo(key._raw);
        return key;
    }

    internal ReadOnlySpan<byte> Encryption => Whole[..Half];
    internal ReadOnlySpan<byte> Mac => Whole[Half..];

    /// <summary>Обе половины подряд. Только чтобы завернуть.</summary>
    public ReadOnlySpan<byte> Whole
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _raw;
        }
    }

    /// <summary>Содержимое masterkey.cryptomator.</summary>
    public byte[] Lock(string phrase)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var kek = Derive(phrase, salt, Cost, BlockSize);
        try
        {
            var version = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(version, Version);
            return JsonSerializer.SerializeToUtf8Bytes(new JsonObject
            {
                ["version"] = Version,
                ["scryptSalt"] = Convert.ToBase64String(salt),
                ["scryptCostParam"] = Cost,
                ["scryptBlockSize"] = BlockSize,
                ["primaryMasterKey"] = Convert.ToBase64String(SafeCrypto.Wrap(kek, Encryption)),
                ["hmacMasterKey"] = Convert.ToBase64String(SafeCrypto.Wrap(kek, Mac)),
                ["versionMac"] = Convert.ToBase64String(HMACSHA256.HashData(Mac, version)),
            });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    /// <returns>null, если фраза не та.</returns>
    /// <exception cref="SafeDamagedException">Файл испорчен.</exception>
    public static SafeKey? Unlock(ReadOnlySpan<byte> file, string phrase)
    {
        var (salt, encryption, mac, cost, block) = Parse(file);
        var kek = Derive(phrase, salt, cost, block);
        byte[]? first = null, second = null, both = null;
        try
        {
            first = SafeCrypto.Unwrap(kek, encryption);
            second = SafeCrypto.Unwrap(kek, mac);
            return first is null || second is null ? null : From(both = [.. first, .. second]);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
            CryptographicOperations.ZeroMemory(first);
            CryptographicOperations.ZeroMemory(second);
            CryptographicOperations.ZeroMemory(both);
        }
    }

    /// <summary>Похож ли файл на целый. Подходит ли к нему фраза, так не узнать.</summary>
    public static bool IsReadable(ReadOnlySpan<byte> file)
    {
        try
        {
            Parse(file);
            return true;
        }
        catch (SafeDamagedException)
        {
            return false;
        }
    }

    private static (byte[] Salt, byte[] Encryption, byte[] Mac, int Cost, int Block) Parse(ReadOnlySpan<byte> file)
    {
        byte[] salt, encryption, mac;
        int cost, block;
        try
        {
            var json = JsonNode.Parse(file)!;
            salt = Convert.FromBase64String((string)json["scryptSalt"]!);
            encryption = Convert.FromBase64String((string)json["primaryMasterKey"]!);
            mac = Convert.FromBase64String((string)json["hmacMasterKey"]!);
            cost = (int)json["scryptCostParam"]!;
            block = (int)json["scryptBlockSize"]!;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or NullReferenceException or ArgumentNullException or OverflowException)
        {
            throw new SafeDamagedException("Файл ключа не читается");
        }

        // Файл мог подложить кто угодно: с большими числами мы заняли бы всю память.
        if (cost < 2 || !BitOperations.IsPow2(cost) || block is < 1 or > 64 || 128L * cost * block > 256 << 20
            || encryption.Length != Half + 8 || mac.Length != Half + 8)
            throw new SafeDamagedException("Файл ключа с недопустимыми числами");
        return (salt, encryption, mac, cost, block);
    }

    private static byte[] Derive(string phrase, byte[] salt, int cost, int block)
    {
        var password = Encoding.UTF8.GetBytes(phrase.Normalize(NormalizationForm.FormC));
        try
        {
            return SafeCrypto.Scrypt(password, salt, cost, block, 1, Half);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(password);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        CryptographicOperations.ZeroMemory(_raw);
    }
}

/// <summary>vault.cryptomator: каким форматом зашифрован сейф. Подписан главным ключом, подменить настройки нельзя.</summary>
public sealed record SafeConfig(string Id, int LongestName)
{
    private const int Format = 8;
    private const string Combo = "SIV_GCM";

    public static SafeConfig Create() => new(Guid.NewGuid().ToString(), 220);

    public string Sign(SafeKey key)
    {
        var body = Encode(new JsonObject { ["kid"] = "masterkeyfile:" + SafeKey.FileName, ["typ"] = "JWT", ["alg"] = "HS256" }) + '.'
            + Encode(new JsonObject { ["jti"] = Id, ["format"] = Format, ["cipherCombo"] = Combo, ["shorteningThreshold"] = LongestName });
        return body + '.' + Base64Url.EncodeToString(HMACSHA256.HashData(key.Whole, Encoding.ASCII.GetBytes(body)));
    }

    /// <exception cref="SafeDamagedException">Файл испорчен, подписан другим ключом или формат мы не умеем.</exception>
    public static SafeConfig Read(string token, SafeKey key)
    {
        try
        {
            if (token.Trim().Split('.') is not [var head, var body, var sign])
                throw new SafeDamagedException("Настройки сейфа не читаются");
            var data = Encoding.ASCII.GetBytes(head + '.' + body);
            var expected = (string?)Decode(head)["alg"] switch
            {
                "HS256" => HMACSHA256.HashData(key.Whole, data),
                "HS384" => HMACSHA384.HashData(key.Whole, data),
                "HS512" => HMACSHA512.HashData(key.Whole, data),
                _ => throw new SafeDamagedException("Неизвестная подпись настроек сейфа"),
            };
            if (!CryptographicOperations.FixedTimeEquals(expected, Base64Url.DecodeFromChars(sign)))
                throw new SafeDamagedException("Настройки сейфа подписаны другим ключом");
            var json = Decode(body);
            if ((int)json["format"]! != Format || (string?)json["cipherCombo"] != Combo)
                throw new SafeDamagedException("Такой формат сейфа не поддерживается");
            return new((string?)json["jti"] ?? "", Math.Clamp((int)json["shorteningThreshold"]!, 36, 220));
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or NullReferenceException or OverflowException)
        {
            throw new SafeDamagedException("Настройки сейфа не читаются");
        }
    }

    private static string Encode(JsonObject json) => Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(json));
    private static JsonNode Decode(string part) => JsonNode.Parse(Base64Url.DecodeFromChars(part))!;
}
