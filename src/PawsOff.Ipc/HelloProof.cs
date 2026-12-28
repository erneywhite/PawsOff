using System.Security.Cryptography;
using System.Text.Json;

namespace PawsOff.Ipc;

/// <summary>Просьба, которую человек подтверждает: PIN или подписью Windows Hello на его месте.</summary>
public interface IConfirmed
{
    int RequestId { get; }
    string Pin { get; }
    IpcMessage With(string pin);
}

/// <summary>
/// Подпись Hello вместо PIN. Подписываем одноразовые данные стража вместе с самой просьбой, поэтому подпись
/// не подойдёт ни к другой просьбе, ни второй раз.
/// </summary>
public static class HelloProof
{
    /// <summary>Окно ставит это на место PIN: подпись <c>PinClient</c> получит сам.</summary>
    public const string Ask = "hello";
    private const string Prefix = "hello:";
    public const int NonceSize = 32;

    /// <summary>Столько ждём человека: он мог отойти за телефоном или искать очки.</summary>
    public static readonly TimeSpan Holds = TimeSpan.FromMinutes(2);

    public static byte[] Data(byte[] nonce, IConfirmed request) =>
        [.. "PawsOff hello v1"u8, .. nonce, .. SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request.With("")))];

    public static string Write(byte[] signature) => Prefix + Convert.ToBase64String(signature);

    /// <returns>null, если это обычный PIN.</returns>
    public static byte[]? Read(string pin)
    {
        if (!pin.StartsWith(Prefix, StringComparison.Ordinal))
            return null;
        var bytes = new byte[pin.Length];
        return Convert.TryFromBase64String(pin[Prefix.Length..], bytes, out var length) ? bytes[..length] : [];
    }
}
