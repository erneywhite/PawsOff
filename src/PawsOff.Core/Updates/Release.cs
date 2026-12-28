using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace PawsOff.Core.Updates;

/// <summary>
/// Выпуск программы, каким его описал автор. Подписан не установщик, а короткий файл о нём: номер версии внутри подписи,
/// поэтому под видом новой не подсунуть старую с уже известными дырами.
/// </summary>
public sealed record Release(Version Version, DateOnly Date, long Size, string Sha256)
{
    public const string FileName = "release.txt", SignatureName = FileName + ".sig", SetupName = "PawsoffSetup.exe";

    /// <summary>
    /// Открытые ключи автора: рабочий и запасной. Убрать отсюда ключ можно только выпуском,
    /// подписанным вторым.
    /// </summary>
    public static readonly IReadOnlyList<string> Keys =
    [
        "AAAAB3NzaC1yc2EAAAADAQABAAACAQCfLkLLvNRSv+3nzwNSpz8xyXDvVE76qOahdmqOUwR3f1nxunIq/EZLzWvH/5apvFl8eCbNO5umfSnwRZm+TkTafHUES2jWu49n172jtN/nLmgWuvAuPxANk8ETHxFC/k4WI3iwcvGuzNHwUqNH4FMBFrNYZMqUujxm+naqrbhmQ6WScY3H/WIjqRIBvqxM7W13j5u89WakXyEqa+jMA+iP4kSOsbvyfUGXVBUXvb/TMYwQDZfrK82DzexYdT9f4y2Su0JmIoD0zeAR1GU4cV+D95D8gZk+pF5GekUo1qyMNUejrgHiKcT5+4+olQ84wQ8YsmP11w5XZKWtv8fT7zBVRf+In5VVRpICe7bcBbzgL30/Me4k4MkshluSjpvB3NtPBRwFMTOZjDjwaQM0gOHBS32ChhA8o8mL6zZYeVicMc+8VcpHN4hD2fhBYCamH4y40ZtsocJIgz7OADAIbHe4MqybDNdyDdbKd/QisXNKChvOWac9YrvffjqlkNVy4jpgJqHmSCLBOut9EgsDTQCH5PzGGp0KKT/s8IM4Zj+hSrzvbXIbnJD3Wes4fpgJxgvTMy5bkrE/A9qSG7kyUx2K0j3cqCpyjl5V2CocOE876SRyfdik8ZiD3QW5n+GphpYHHNamA5ywwLthy6CEdRTCIt11IJ0GvWj92Jdoq0UngQ==",
        "AAAAB3NzaC1yc2EAAAADAQABAAACAQDhETG1LzbtRJdkzeuGEPb97qTiD5MAfvoj1xhlc/pVBnyhr+24cpHPC6eOzFOyJevNk1KcNxvt+IGDsxAYl2OYr8DK/tY3AqRSkNBNgfboThj6X3csAYu050v4tTTxAbhK/jdjAO32suXUxYV2r8BALIo+3D2U8bY35Vj74oejhnT1mO66d3lHDIHOX0rtzHuQOEYtf1uaczmFKm/v5x44NnICnAVkm4o4VUbmQPa/1FpnaTiRXpqM5aw5+gFSqMxr0aACxYJqfSgNoBxRZa8VSOhS7SC51btrbCD36rR4joBs15ztO+t4Y+u2k3WxVMukY+RNO9mwTcPFs4SZeCM95tNASs9va82NHF/2BXeDrPQJzi4yWNl+yKSd5Om46JUyN7not/ikp9VZ0gUunvbBZgHXABvjQ1p1gD4geWcQ3IPkzPueSOgZslAusQsbF5z4svUv0oTU9ErvTS+bRuVTqpDrp591AOjKdDlMW7kCXORcRw61ilGQknUQEU6F+S4TbHH3ZYNaHcFCiFzapjcrmL9WSfqfcZs8a+BJk5vUWX+LWJYcDRW76VzKSndg8SWPTkxe18wjndyUlzNkuStCvqxr0n+U/7LasmkB1zJIUG3Jdqjjnx6l9hCmhx1lnXtmjQXOfYCx/Gb8lkpW/RmnbT7bdlxXrOBubrTqWLIR5w==",
#if TEST_RELEASES
        // Проверочная сборка со своим сервером выпусков: подписывать её настоящим ключом незачем.
        "AAAAB3NzaC1yc2EAAAADAQABAAACAQDS87cpD0I49WU7mPwt3gNlJuoSP5yMGXYQ9AGTnIBZZuNLi6zn7uvFZWp2Xj0G0DQ2b3JjDKadnTuhy2KYc1AH2/9rn49uPkMIWc65Kw3Jc4+HDEOCP/4ivNNDxsLpBMYCNTulSfb/ldOzO6YfxByY3Q7SxiAscR3DVpWNYMF4rmF4AnIbPGmi3v52pOuacgjAuR50ucevkqEva1IIOQHCqgGKTOznqI1yGu1x9vLyQcwEm7IO0SmX2ySoEmYZ0H03eQRbSp86i120rs9fFJ0mdGfgqyuUkJebGx5H5b5BLN2Adgv4RkjtEhfTv92ayxSz+Gq16TeGoKluoXQOL9CRQSsanzIWTBJeN7ABoXBRtYKJ2MlUCw4cjIjstnAbI4HwFWyKnho81hP82zsjk9PcxxLV4VDENzUIVUpC/FBcRth+kwZvjh3S110mBu/MGV6y8ge7chP6O1vV4MCJRKwICm286BaPNwFhjLT5HMVE0v6rWvWD1NX/PZX2BN5l3L0f3Lfw/dq7pj5DJB616XvyWRoURHRn5pCtrdxiu+ubXQU2f3cf8XAsHnuKQvrcD/5cDXt2YmTEEk7PaQrtR5HGjeflamzsPvNGTxGKW4qMPTyWTiUhNGOEsvrN+b2PFuq0IYoo3GZ/TX2D34Z8bYsDtMRuPYjo8P0wRhAIJURmUw==",
#endif
    ];

    /// <returns>null, если подпись не наша или в файле не то.</returns>
    public static Release? Open(byte[] file, string signature, IReadOnlyList<string>? keys = null) =>
        SshSignature.IsValid(file, signature, "pawsoff-release", keys ?? Keys) ? Parse(Encoding.UTF8.GetString(file)) : null;

    private static Release? Parse(string text)
    {
        var lines = text.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n').Select(l => l.Split(' ', 2)).ToArray();
        string? Get(string name) => lines.Where(l => l[0] == name && l.Length == 2).Select(l => l[1]).SingleOrDefault();
        try
        {
            return Get("pawsoff") == "1" && Version.TryParse(Get("version"), out var version) && version.Build >= 0 && version.Revision < 0
                && DateOnly.TryParseExact(Get("date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                && long.TryParse(Get("size"), NumberStyles.None, CultureInfo.InvariantCulture, out var size) && size > 0
                && Get("sha256") is { Length: 64 } hash && hash.All(char.IsAsciiHexDigit)
                ? new(version, date, size, hash) : null;
        }
        catch (InvalidOperationException)
        {
            return null; // строка повторяется
        }
    }
}

/// <summary>
/// Подпись, которую делает <c>ssh-keygen -Y sign</c>: закрытый ключ автора наружу не выходит, а подписывать им умеет
/// только SSH. Принимаем одни RSA: Ed25519 в .NET нет, а чужую реализацию ради него тащить незачем.
/// </summary>
public static class SshSignature
{
    private const string Head = "-----BEGIN SSH SIGNATURE-----", Tail = "-----END SSH SIGNATURE-----";
    private static readonly byte[] Magic = "SSHSIG"u8.ToArray();

    /// <param name="purpose">Для чего подписано: подпись этим же ключом под чем-то другим не подойдёт.</param>
    /// <param name="keys">Кому верим, в том виде, в каком ключ записан в файле .pub.</param>
    public static bool IsValid(byte[] message, string armored, string purpose, IReadOnlyList<string> keys)
    {
        try
        {
            var text = armored.Trim();
            if (!text.StartsWith(Head, StringComparison.Ordinal) || !text.EndsWith(Tail, StringComparison.Ordinal))
                return false;
            var blob = new Reader(Convert.FromBase64String(text[Head.Length..^Tail.Length]));
            if (!blob.Take(Magic.Length).SequenceEqual(Magic) || blob.Number() != 1)
                return false;
            var key = blob.Field();
            var space = blob.Field();
            var reserved = blob.Field();
            var hash = blob.Field();
            var signature = new Reader(blob.Field());
            if (!blob.IsOver || Text(space) != purpose || Text(hash) != "sha512" || !keys.Any(k => Convert.FromBase64String(k).AsSpan().SequenceEqual(key)))
                return false;
            // Старый ssh-rsa это SHA-1.
            if (Text(signature.Field()) != "rsa-sha2-512")
                return false;
            var value = signature.Field();
            var parts = new Reader(key);
            if (!signature.IsOver || Text(parts.Field()) != "ssh-rsa")
                return false;
            using var rsa = RSA.Create(new RSAParameters { Exponent = Positive(parts.Field()), Modulus = Positive(parts.Field()) });
            byte[] signed = [.. Magic, .. Pack(space), .. Pack(reserved), .. Pack(hash), .. Pack(SHA512.HashData(message))];
            return rsa.KeySize >= 3072 && rsa.VerifyData(signed, value, HashAlgorithmName.SHA512, RSASignaturePadding.Pkcs1);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or InvalidDataException)
        {
            return false;
        }
    }

    private static string Text(byte[] bytes) => Encoding.ASCII.GetString(bytes);

    // SSH дописывает ноль впереди, чтобы число не приняли за отрицательное.
    private static byte[] Positive(byte[] number) => number is [0, .. var rest] ? rest : number;

    private static byte[] Pack(byte[] bytes)
    {
        var packed = new byte[4 + bytes.Length];
        BinaryPrimitives.WriteInt32BigEndian(packed, bytes.Length);
        bytes.CopyTo(packed, 4);
        return packed;
    }

    private sealed class Reader(byte[] data)
    {
        private int _at;
        public bool IsOver => _at == data.Length;
        public uint Number() => BinaryPrimitives.ReadUInt32BigEndian(Take(4));
        public byte[] Field() => Take(Number());

        public byte[] Take(long count)
        {
            if (count > data.Length - _at)
                throw new InvalidDataException("подпись обрезана");
            var part = data[_at..(_at + (int)count)];
            _at += (int)count;
            return part;
        }
    }
}
