using System.Text;
using System.Text.RegularExpressions;

namespace PawsOff.Core.Catalog;

/// <summary>Ssh: точно ключ для серверов. Pem: общий формат, так хранят и ключи серверов, и ключи сайтов.</summary>
public enum KeyKind { Ssh, Pem }

/// <param name="HasPassword">false: ключ сработает у любого, кто его скопирует. null: по началу файла не видно.</param>
public sealed record FoundKey(string Path, KeyKind Kind, bool? HasPassword);

/// <summary>Читает только начало файла: сканеру больше ничего из содержимого не нужно.</summary>
public interface IFileHead
{
    /// <summary>null, если файл не открылся.</summary>
    byte[]? Read(string path, int count);
}

/// <summary>
/// Узнаёт закрытые ключи по первой строке. По одному имени нельзя: ключ могут звать как угодно,
/// а в .pem чаще лежит открытый сертификат.
/// </summary>
public static partial class KeyFile
{
    /// <summary>Хватает на заголовок и отметку о пароле, до самого секрета в большинстве форматов не доходит.</summary>
    public const int HeadSize = 128;

    private const int MinSize = 100, MaxSize = 32 * 1024;

    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { "", ".ppk", ".pem", ".key", ".openssh", ".priv", ".rsa", ".ed25519", ".txt", ".bak", ".old" };

    [GeneratedRegex(@"id_(rsa|dsa|ecdsa|ed25519)|ssh|key|ключ", RegexOptions.IgnoreCase)]
    private static partial Regex TellingName();

    [GeneratedRegex("^-----BEGIN (OPENSSH |RSA |DSA |EC |ENCRYPTED )?PRIVATE KEY-----")]
    private static partial Regex PemHeader();

    [GeneratedRegex(@"^\s*IdentityFile[\s=]+(""(?<p>[^""]+)""|(?<p>\S.*?))\s*$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex IdentityFile();

    /// <summary>Стоит ли заглядывать в файл. Без этого пришлось бы открыть все файлы на дисках.</summary>
    public static bool IsCandidate(string name, FileAttributes attributes, long size)
    {
        // Файл из облака, которого нет на диске: открыть его значит скачать.
        const FileAttributes inCloud = FileAttributes.Offline | (FileAttributes)0x40000 | (FileAttributes)0x400000;
        return size is >= MinSize and <= MaxSize
            && (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | inCloud)) == 0
            && !name.EndsWith(".pub", StringComparison.OrdinalIgnoreCase)
            // Ключи самого сервера SSH: их читает только администратор, и человек ими никуда не входит.
            && !name.StartsWith("ssh_host_", StringComparison.OrdinalIgnoreCase)
            && (Extensions.Contains(Path.GetExtension(name)) || TellingName().IsMatch(name));
    }

    public static (KeyKind Kind, bool? HasPassword)? Recognize(ReadOnlySpan<byte> head)
    {
        var text = Encoding.UTF8.GetString(head).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (text.StartsWith("PuTTY-User-Key-File-", StringComparison.Ordinal))
            return (KeyKind.Ssh, text.Contains("Encryption: none") ? false : text.Contains("Encryption: ") ? true : null);
        if (text.StartsWith("---- BEGIN SSH2 ENCRYPTED PRIVATE KEY", StringComparison.Ordinal))
            return (KeyKind.Ssh, null);
        if (PemHeader().Match(text) is not { Success: true } match)
            return null;
        return match.Groups[1].Value switch
        {
            // «openssh-key-v1», ноль, длина 4 и слово none в base64: шифра нет.
            "OPENSSH " => (KeyKind.Ssh, !text[match.Length..].TrimStart().StartsWith("b3BlbnNzaC1rZXktdjEAAAAABG5vbmU", StringComparison.Ordinal)),
            "ENCRYPTED " => (KeyKind.Pem, true),
            "" => (KeyKind.Pem, false),
            _ => (KeyKind.Pem, text.Contains("ENCRYPTED")),
        };
    }

    /// <summary>Ключи, на которые ссылается .ssh\config. Полные пути, только с местных дисков.</summary>
    public static IReadOnlyList<string> FromSshConfig(string config, string userProfile) =>
        [.. IdentityFile().Matches(config).Select(m => m.Groups["p"].Value.Trim())
            .Select(p => p.StartsWith('~') || p.StartsWith("%d") ? userProfile + p[(p[0] == '~' ? 1 : 2)..] : p)
            .Select(p => p.Replace('/', '\\'))
            .Where(p => p.Length > 3 && char.IsAsciiLetter(p[0]) && p[1] == ':' && p[2] == '\\' && !p.Contains("..") && !p.Contains('%'))
            .Distinct(StringComparer.OrdinalIgnoreCase)];
}

public sealed class PhysicalFileHead : IFileHead
{
    public byte[]? Read(string path, int count)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            var buffer = new byte[count];
            return buffer[..file.ReadAtLeast(buffer, count, throwOnEndOfStream: false)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }
}
