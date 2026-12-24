using System.Security.Cryptography;
using System.Text;

namespace PawsOff.Core.Safe;

/// <summary>
/// Имена и места на диске. Все папки сейфа лежат плоско в d\XX\…, место папки считается из её номера, а номер родителя
/// подмешан в имя: перенести файл в другую папку, не зная ключа, нельзя.
/// </summary>
public sealed class SafeNames(SafeKey key, SafeConfig config)
{
    public const string Suffix = ".c9r", LongSuffix = ".c9s";
    public const string FolderFile = "dir.c9r", LinkFile = "symlink.c9r", ContentFile = "contents.c9r", NameFile = "name.c9s", BackupFile = "dirid.c9r";
    private static readonly UTF8Encoding Strict = new(false, throwOnInvalidBytes: true);

    /// <summary>Зашифрованное имя, пусть и длиннее, чем можно на диске: см. <see cref="Short"/>.</summary>
    /// <exception cref="ArgumentException">В имени половина суррогатной пары: такое в UTF-8 не записать.</exception>
    public string Encrypt(string name, string folderId) =>
        Base64(SafeCrypto.SivEncrypt(key.Encryption, key.Mac, Strict.GetBytes(name.Normalize(NormalizationForm.FormC)), Strict.GetBytes(folderId))) + Suffix;

    /// <returns>null, если имя зашифровано не этим ключом, из другой папки или в Windows такого имени быть не может.</returns>
    public string? Decrypt(string cipher, string folderId)
    {
        if (!cipher.EndsWith(Suffix, StringComparison.Ordinal))
            return null;
        try
        {
            var bytes = Convert.FromBase64String(cipher[..^Suffix.Length].Replace('-', '+').Replace('_', '/'));
            return SafeCrypto.SivDecrypt(key.Encryption, key.Mac, bytes, Strict.GetBytes(folderId)) is { } plain
                && Strict.GetString(plain) is var name && IsAllowed(name) ? name : null;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            return null;
        }
    }

    public bool IsLong(string cipher) => cipher.Length > config.LongestName;

    /// <summary>Имя папки, которая заменяет файл со слишком длинным именем. Само имя лежит в ней, в name.c9s.</summary>
    public static string Short(string cipher) => Base64(SHA1.HashData(Encoding.UTF8.GetBytes(cipher))) + LongSuffix;

    /// <summary>Где на диске лежит содержимое папки с этим номером, относительно корня сейфа.</summary>
    public string Place(string folderId)
    {
        var hash = Base32(SHA1.HashData(SafeCrypto.SivEncrypt(key.Encryption, key.Mac, Strict.GetBytes(folderId))));
        return Path.Combine("d", hash[..2], hash[2..]);
    }

    /// <summary>Сейф могли заполнить на другой системе: имя с косой чертой увело бы за пределы папки.</summary>
    public static bool IsAllowed(string name) => name.Length is > 0 and <= 255 && name is not ("." or "..")
        && name.AsSpan().IndexOfAny("\\/:*?\"<>|") < 0 && !name.Any(c => c < ' ') && name[^1] is not (' ' or '.');

    private static string Base64(byte[] data) => Convert.ToBase64String(data).Replace('+', '-').Replace('/', '_');

    private static string Base32(byte[] data)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var text = new StringBuilder(data.Length * 8 / 5);
        for (var bit = 0; bit < data.Length * 8; bit += 5)
        {
            var value = 0;
            for (var i = bit; i < bit + 5; i++)
                value = value << 1 | (i < data.Length * 8 ? data[i / 8] >> 7 - i % 8 & 1 : 0);
            text.Append(alphabet[value]);
        }

        return text.ToString();
    }
}
