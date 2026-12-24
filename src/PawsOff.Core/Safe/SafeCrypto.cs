using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace PawsOff.Core.Safe;

/// <summary>Чего нет в .NET, а формату Cryptomator нужно: AES-SIV, scrypt и обёртка ключа без дополнения.</summary>
internal static class SafeCrypto
{
    /// <summary>AES-SIV (RFC 5297). Одинаковое имя в одной папке всегда даёт одинаковый шифротекст, по нему файл и ищем.</summary>
    public static byte[] SivEncrypt(ReadOnlySpan<byte> ctrKey, ReadOnlySpan<byte> macKey, ReadOnlySpan<byte> plain, params ReadOnlySpan<byte[]> associated)
    {
        var result = new byte[16 + plain.Length];
        var tag = S2V(macKey, plain, associated);
        tag.CopyTo(result, 0);
        Ctr(ctrKey, tag, plain, result.AsSpan(16));
        return result;
    }

    /// <returns>null, если шифротекст не наш или испорчен.</returns>
    public static byte[]? SivDecrypt(ReadOnlySpan<byte> ctrKey, ReadOnlySpan<byte> macKey, ReadOnlySpan<byte> cipher, params ReadOnlySpan<byte[]> associated)
    {
        if (cipher.Length < 16)
            return null;
        var plain = new byte[cipher.Length - 16];
        Ctr(ctrKey, cipher[..16], cipher[16..], plain);
        return CryptographicOperations.FixedTimeEquals(S2V(macKey, plain, associated), cipher[..16]) ? plain : null;
    }

    private static byte[] S2V(ReadOnlySpan<byte> key, ReadOnlySpan<byte> plain, ReadOnlySpan<byte[]> associated)
    {
        using var aes = Create(key);
        var d = Cmac(aes, new byte[16]);
        foreach (var data in associated)
        {
            Double(d);
            Xor(d, Cmac(aes, data));
        }

        byte[] last;
        if (plain.Length >= 16)
        {
            last = plain.ToArray();
            Xor(last.AsSpan(last.Length - 16), d);
        }
        else
        {
            Double(d);
            last = new byte[16];
            plain.CopyTo(last);
            last[plain.Length] = 0x80;
            Xor(last, d);
        }

        return Cmac(aes, last);
    }

    // RFC 4493.
    private static byte[] Cmac(Aes aes, ReadOnlySpan<byte> data)
    {
        var sub = aes.EncryptEcb(new byte[16], PaddingMode.None);
        Double(sub);
        var whole = data.Length > 0 && data.Length % 16 == 0;
        var padded = new byte[whole ? data.Length : (data.Length / 16 + 1) * 16];
        data.CopyTo(padded);
        if (!whole)
        {
            padded[data.Length] = 0x80;
            Double(sub);
        }

        Xor(padded.AsSpan(padded.Length - 16), sub);
        return aes.EncryptCbc(padded, new byte[16], PaddingMode.None)[^16..];
    }

    private static void Ctr(ReadOnlySpan<byte> key, ReadOnlySpan<byte> tag, ReadOnlySpan<byte> input, Span<byte> output)
    {
        using var aes = Create(key);
        var counters = new byte[(input.Length + 15) / 16 * 16];
        Span<byte> start = stackalloc byte[16];
        tag.CopyTo(start);
        start[8] &= 0x7F;
        start[12] &= 0x7F;
        var counter = BinaryPrimitives.ReadUInt128BigEndian(start);
        for (var i = 0; i < counters.Length; i += 16)
            BinaryPrimitives.WriteUInt128BigEndian(counters.AsSpan(i), counter++);
        var stream = aes.EncryptEcb(counters, PaddingMode.None);
        for (var i = 0; i < input.Length; i++)
            output[i] = (byte)(input[i] ^ stream[i]);
    }

    // Умножение на x в поле GF(2^128).
    private static void Double(Span<byte> block)
    {
        var value = BinaryPrimitives.ReadUInt128BigEndian(block);
        BinaryPrimitives.WriteUInt128BigEndian(block, value << 1 ^ (value >> 127) * 0x87);
    }

    private static void Xor(Span<byte> target, ReadOnlySpan<byte> other)
    {
        for (var i = 0; i < target.Length; i++)
            target[i] ^= other[i];
    }

    private static Aes Create(ReadOnlySpan<byte> key)
    {
        var aes = Aes.Create();
        aes.SetKey(key);
        return aes;
    }

    private const ulong WrapMark = 0xA6A6A6A6A6A6A6A6;

    /// <summary>AES Key Wrap (RFC 3394). В .NET есть только вариант с дополнением, у него другой результат.</summary>
    public static byte[] Wrap(ReadOnlySpan<byte> kek, ReadOnlySpan<byte> key)
    {
        using var aes = Create(kek);
        var n = key.Length / 8;
        var result = new byte[key.Length + 8];
        key.CopyTo(result.AsSpan(8));
        var a = WrapMark;
        var block = new byte[16];
        for (var j = 0; j < 6; j++)
        {
            for (var i = 1; i <= n; i++)
            {
                BinaryPrimitives.WriteUInt64BigEndian(block, a);
                result.AsSpan(i * 8, 8).CopyTo(block.AsSpan(8));
                aes.EncryptEcb(block, block, PaddingMode.None);
                a = BinaryPrimitives.ReadUInt64BigEndian(block) ^ (ulong)(n * j + i);
                block.AsSpan(8).CopyTo(result.AsSpan(i * 8));
            }
        }

        BinaryPrimitives.WriteUInt64BigEndian(result, a);
        return result;
    }

    /// <returns>null, если ключ обёртки не тот.</returns>
    public static byte[]? Unwrap(ReadOnlySpan<byte> kek, ReadOnlySpan<byte> wrapped)
    {
        if (wrapped.Length < 24 || wrapped.Length % 8 != 0)
            return null;
        using var aes = Create(kek);
        var n = wrapped.Length / 8 - 1;
        var key = wrapped[8..].ToArray();
        var a = BinaryPrimitives.ReadUInt64BigEndian(wrapped);
        var block = new byte[16];
        for (var j = 5; j >= 0; j--)
        {
            for (var i = n; i >= 1; i--)
            {
                BinaryPrimitives.WriteUInt64BigEndian(block, a ^ (ulong)(n * j + i));
                key.AsSpan((i - 1) * 8, 8).CopyTo(block.AsSpan(8));
                aes.DecryptEcb(block, block, PaddingMode.None);
                a = BinaryPrimitives.ReadUInt64BigEndian(block);
                block.AsSpan(8).CopyTo(key.AsSpan((i - 1) * 8));
            }
        }

        CryptographicOperations.ZeroMemory(block);
        if (a == WrapMark)
            return key;
        CryptographicOperations.ZeroMemory(key);
        return null;
    }

    /// <summary>scrypt (RFC 7914).</summary>
    public static byte[] Scrypt(byte[] password, byte[] salt, int cost, int blockSize, int parallel, int length)
    {
        var words = 32 * blockSize;
        var bytes = Rfc2898DeriveBytes.Pbkdf2(password, salt, 1, HashAlgorithmName.SHA256, parallel * words * 4);
        var table = new uint[(long)cost * words];
        var x = new uint[words];
        var y = new uint[words];
        for (var p = 0; p < parallel; p++)
        {
            var part = bytes.AsSpan(p * words * 4, words * 4);
            for (var i = 0; i < words; i++)
                x[i] = BinaryPrimitives.ReadUInt32LittleEndian(part[(i * 4)..]);
            for (var i = 0; i < cost; i++)
            {
                x.CopyTo(table.AsSpan(i * words));
                BlockMix(x, y);
                (x, y) = (y, x);
            }

            for (var i = 0; i < cost; i++)
            {
                var row = table.AsSpan((int)(x[words - 16] & (uint)(cost - 1)) * words, words);
                for (var k = 0; k < words; k++)
                    x[k] ^= row[k];
                BlockMix(x, y);
                (x, y) = (y, x);
            }

            for (var i = 0; i < words; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(part[(i * 4)..], x[i]);
        }

        var key = Rfc2898DeriveBytes.Pbkdf2(password, bytes, 1, HashAlgorithmName.SHA256, length);
        CryptographicOperations.ZeroMemory(bytes);
        Array.Clear(table);
        Array.Clear(x);
        Array.Clear(y);
        return key;
    }

    private static void BlockMix(uint[] input, uint[] output)
    {
        Span<uint> x = stackalloc uint[16];
        var blocks = input.Length / 16;
        input.AsSpan(input.Length - 16).CopyTo(x);
        for (var i = 0; i < blocks; i++)
        {
            for (var k = 0; k < 16; k++)
                x[k] ^= input[i * 16 + k];
            Salsa(x);
            x.CopyTo(output.AsSpan((i / 2 + (i % 2 == 0 ? 0 : blocks / 2)) * 16));
        }
    }

    // Salsa20/8.
    private static void Salsa(Span<uint> b)
    {
        Span<uint> x = stackalloc uint[16];
        b.CopyTo(x);
        for (var i = 0; i < 4; i++)
        {
            Quarter(x, 0, 4, 8, 12);
            Quarter(x, 5, 9, 13, 1);
            Quarter(x, 10, 14, 2, 6);
            Quarter(x, 15, 3, 7, 11);
            Quarter(x, 0, 1, 2, 3);
            Quarter(x, 5, 6, 7, 4);
            Quarter(x, 10, 11, 8, 9);
            Quarter(x, 15, 12, 13, 14);
        }

        for (var i = 0; i < 16; i++)
            b[i] += x[i];
    }

    private static void Quarter(Span<uint> x, int a, int b, int c, int d)
    {
        x[b] ^= BitOperations.RotateLeft(x[a] + x[d], 7);
        x[c] ^= BitOperations.RotateLeft(x[b] + x[a], 9);
        x[d] ^= BitOperations.RotateLeft(x[c] + x[b], 13);
        x[a] ^= BitOperations.RotateLeft(x[d] + x[c], 18);
    }
}
