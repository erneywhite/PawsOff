using System.Security.Cryptography;
using System.Text;
using PawsOff.Core.Updates;

namespace PawsOff.Tests;

public sealed class ReleaseTests : IDisposable
{
    // Настоящая подпись ssh-keygen тестовым ключом: свой разбор сверяем с чужой программой, а не с самим собой.
    private const string Real = "pawsoff 1\nversion 0.2.0\ndate 2026-12-27\nsize 1000\nsha256 0000000000000000000000000000000000000000000000000000000000000007\n";
    private const string RealSignature = "-----BEGIN SSH SIGNATURE-----\nU1NIU0lHAAAAAQAAAhcAAAAHc3NoLXJzYQAAAAMBAAEAAAIBANLztykPQjj1ZTuY/C3eA2\nUm6hI/nIwZdhD0AZOcgFlm40uLrOfu68VlanZePQbQNDZvcmMMpp2dO6HLYphzUAfb/2uf\nj24+QwhZzrkrDclzj4cMQ4I//iK800PGwukExgI1O6VJ9v+V07M7ph/EHJjdDtLGICxxHc\nNWlY1gwXiuYXgCchs8aaLe/nak65pyCMC5HnS5x6+SoS9rUgg5AcKqAYpM7OeojXIa7XH2\n8vJBzASbsg7RKZfbJKgSZhnQfTd5BFtKnzqLXbSuz18UnSZ0Z+CrK5SQl5sbHkflvkEs3Y\nB2C/hGSO0SF9O/3ZrLFLP4arXpN4agqW6hdA4v0JFBKxqfMhZMEl43sAGhcFG1gonYyVQL\nDhyMiOy2cBsjgfAVbIqeGjzWE/zbOyOT09zHEtXhUMQ3NQhVSkL8UFxG2H6TBm+OHdLXXS\nYG78wZXrLyB7tyE/o7W9XgwIlErAgKbbzoFo83AWGMtPkcxUTS/qta9YPU1f89lfYE3mXc\nvR/ct/D92rumPkMkHrXpe/JZGhREdGfmkK2t3GK765tdBTZ/dx/xcCwee4pC+twP/lwNe3\nZiZMQSTs9pCu1HkcaN5+VqbOw+80ZPEYpbiow9PJZOJSE0Y4Sy+s35vY8W6rQhiijcZn9N\nfYPfhnxtiwO0xG49iOjw/TBGEAglRGZTAAAAD3Bhd3NvZmYtcmVsZWFzZQAAAAAAAAAGc2\nhhNTEyAAACFAAAAAxyc2Etc2hhMi01MTIAAAIAD3j2CogZbbiMq9dU+5wJqNELAKncnpar\nUeMp7tnmRP+8Or/T7FENmMToHIksqJ2Y1e4RpCUI/3bxvTfuGLtIcu/wS6nJCrJD59sAMN\nZ5hrzfUrv1L6nwBFTl9AmCagRffwWK5NjJciOSVKVOhKOh1+b2aM1pnk4Yu7Qq2URLwqIa\n3g8jejQT4+4koOZbK+ejjnXosNPJsBYGRJI1isXVRNlpgHF+EXLKV54BEjw9k77tOF8YdN\n62Qdix08lZHfje+4yZjZC+2/DVRsdmASEx4VXkybB6AnhF49UK5DfTsbPMjaH3GH42arN2\nX9IxaekU0BYNev7Gtj1To6f+o1OKZE+jJNgW4ztQeiO3UeoYsRR0nBH90Tjwmw3yWPEdDa\nxcAl0w97QWiifmRdBPhqIxzOiLvZsO5gkeu6EnJw7AkEUbwgSeIEzvrpHaqJ+JOdAaBPMW\n4dJmhhZWT7O70qwG5c2OGZQNiUHsp2QJxOcV7gn5+T2e/3mmZSO8QsgA9EWoNMWdXNOJyB\nc00A7nCSsEEfZsbOXqQB0RTo2Y4iP0XTo5I3jgitL1djI+flaA8aBSDd/MNYXCWqGrRO+X\n0Ie2eFJ/sHpJ/4DL9jHMLLNmwY9ULdo1Wtt8KwwTPLN0hoJu4DIEqDyGSznSwbB9vp4iIn\nln3GyGOaKbwbOufRODf8s=\n-----END SSH SIGNATURE-----";
    private const string TestKey = "AAAAB3NzaC1yc2EAAAADAQABAAACAQDS87cpD0I49WU7mPwt3gNlJuoSP5yMGXYQ9AGTnIBZZuNLi6zn7uvFZWp2Xj0G0DQ2b3JjDKadnTuhy2KYc1AH2/9rn49uPkMIWc65Kw3Jc4+HDEOCP/4ivNNDxsLpBMYCNTulSfb/ldOzO6YfxByY3Q7SxiAscR3DVpWNYMF4rmF4AnIbPGmi3v52pOuacgjAuR50ucevkqEva1IIOQHCqgGKTOznqI1yGu1x9vLyQcwEm7IO0SmX2ySoEmYZ0H03eQRbSp86i120rs9fFJ0mdGfgqyuUkJebGx5H5b5BLN2Adgv4RkjtEhfTv92ayxSz+Gq16TeGoKluoXQOL9CRQSsanzIWTBJeN7ABoXBRtYKJ2MlUCw4cjIjstnAbI4HwFWyKnho81hP82zsjk9PcxxLV4VDENzUIVUpC/FBcRth+kwZvjh3S110mBu/MGV6y8ge7chP6O1vV4MCJRKwICm286BaPNwFhjLT5HMVE0v6rWvWD1NX/PZX2BN5l3L0f3Lfw/dq7pj5DJB616XvyWRoURHRn5pCtrdxiu+ubXQU2f3cf8XAsHnuKQvrcD/5cDXt2YmTEEk7PaQrtR5HGjeflamzsPvNGTxGKW4qMPTyWTiUhNGOEsvrN+b2PFuq0IYoo3GZ/TX2D34Z8bYsDtMRuPYjo8P0wRhAIJURmUw==";

    private readonly RSA _rsa = RSA.Create(3072);
    private string Key => KeyOf(_rsa);
    internal static string KeyOf(RSA rsa) => Convert.ToBase64String(PublicKey(rsa));
    internal static string Sign(string text, RSA by) => Sign(text, by, "pawsoff-release", "rsa-sha2-512", null, "");
    public void Dispose() => _rsa.Dispose();

    private static byte[] Pack(byte[] b) => [(byte)(b.Length >> 24), (byte)(b.Length >> 16), (byte)(b.Length >> 8), (byte)b.Length, .. b];
    private static byte[] Pack(string s) => Pack(Encoding.ASCII.GetBytes(s));

    private static byte[] PublicKey(RSA rsa)
    {
        var p = rsa.ExportParameters(false);
        return [.. Pack("ssh-rsa"), .. Pack(p.Exponent!), .. Pack([0, .. p.Modulus!])];
    }

    private string Sign(string text, string purpose = "pawsoff-release", string algorithm = "rsa-sha2-512", RSA? by = null, byte[]? shown = null, string extra = "") =>
        Sign(text, by ?? _rsa, purpose, algorithm, shown, extra);

    private static string Sign(string text, RSA by, string purpose, string algorithm, byte[]? shown, string extra)
    {
        byte[] signed = [.. "SSHSIG"u8, .. Pack(purpose), .. Pack(""), .. Pack("sha512"), .. Pack(SHA512.HashData(Encoding.UTF8.GetBytes(text)))];
        var value = by.SignData(signed, HashAlgorithmName.SHA512, RSASignaturePadding.Pkcs1);
        byte[] blob = [.. "SSHSIG"u8, 0, 0, 0, 1, .. Pack(shown ?? PublicKey(by)), .. Pack(purpose), .. Pack(""), .. Pack("sha512"),
            .. Pack([.. Pack(algorithm), .. Pack(value)]), .. Encoding.ASCII.GetBytes(extra)];
        return $"-----BEGIN SSH SIGNATURE-----\n{Convert.ToBase64String(blob, Base64FormattingOptions.InsertLineBreaks)}\n-----END SSH SIGNATURE-----\n";
    }

    private Release? Open(string text, string signature) => Release.Open(Encoding.UTF8.GetBytes(text), signature, [Key]);

    [Fact]
    public void Signature_made_by_ssh_keygen_is_accepted()
    {
        var release = Release.Open(Encoding.UTF8.GetBytes(Real), RealSignature, ["", TestKey]);
        Assert.Equal(new Release(new(0, 2, 0), new(2026, 12, 27), 1000, new string('0', 63) + "7"), release);
        Assert.Null(Release.Open(Encoding.UTF8.GetBytes(Real.Replace("0.2.0", "0.3.0")), RealSignature, [TestKey]));
        Assert.Null(Release.Open(Encoding.UTF8.GetBytes(Real), RealSignature, [Key]));
    }

    [Fact]
    public void Program_trusts_two_strong_keys_and_not_the_test_one()
    {
        Assert.Equal(2, Release.Keys.Distinct().Count());
        // 4096 бит: 535 байт вместе с заголовком.
        Assert.All(Release.Keys, k => Assert.Equal(535, Convert.FromBase64String(k).Length));
        Assert.DoesNotContain(TestKey, Release.Keys);
        Assert.Null(Release.Open(Encoding.UTF8.GetBytes(Real), RealSignature));
    }

    [Fact]
    public void Only_our_key_for_this_very_purpose_counts()
    {
        Assert.NotNull(Open(Real, Sign(Real)));
        using var other = RSA.Create(3072);
        Assert.Null(Open(Real, Sign(Real, by: other)));
        // Подписал чужой, а ключ внутри написал наш.
        Assert.Null(Open(Real, Sign(Real, by: other, shown: PublicKey(_rsa))));
        Assert.Null(Open(Real, Sign(Real, purpose: "git")));
        Assert.Null(Open(Real, Sign(Real, algorithm: "ssh-rsa")));
        Assert.Null(Open(Real, Sign(Real, extra: "ещё")));
        using var small = RSA.Create(2048);
        Assert.Null(Release.Open(Encoding.UTF8.GetBytes(Real), Sign(Real, by: small), [Convert.ToBase64String(PublicKey(small))]));
    }

    [Fact]
    public void Broken_signature_is_refused_and_does_not_throw()
    {
        var good = Sign(Real);
        Assert.Null(Open(Real, ""));
        Assert.Null(Open(Real, "Not Found"));
        Assert.Null(Open(Real, "-----BEGIN SSH SIGNATURE-----\n-----END SSH SIGNATURE-----"));
        var bytes = Convert.FromBase64String(string.Concat(good.Split('\n')[1..^2]).Replace("\r", ""));
        for (var cut = 0; cut < bytes.Length; cut += 7)
            Assert.Null(Open(Real, $"-----BEGIN SSH SIGNATURE-----\n{Convert.ToBase64String(bytes[..cut])}\n-----END SSH SIGNATURE-----"));
        // Длина поля в 4 ГБ.
        byte[] huge = [.. bytes[..10], 255, 255, 255, 255, .. bytes[14..]];
        Assert.Null(Open(Real, $"-----BEGIN SSH SIGNATURE-----\n{Convert.ToBase64String(huge)}\n-----END SSH SIGNATURE-----"));
    }

    [Theory]
    [InlineData("version 0.2.0", "version 0.2")]
    [InlineData("version 0.2.0", "version 0.2.0.1")]
    [InlineData("version 0.2.0", "version 0.2.0\nversion 0.9.0")]
    [InlineData("pawsoff 1", "pawsoff 2")]
    [InlineData("size 1000", "size -1")]
    [InlineData("size 1000\n", "")]
    [InlineData("date 2026-12-27", "date завтра")]
    [InlineData("0000007", "000000z")]
    public void Signed_nonsense_is_refused(string from, string to)
    {
        var text = Real.Replace(from, to);
        Assert.Null(Open(text, Sign(text)));
    }
}
