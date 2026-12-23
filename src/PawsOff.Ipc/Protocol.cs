using System.Buffers.Binary;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;

namespace PawsOff.Ipc;

public sealed class IpcProtocolException(ErrorCode code, string message) : Exception(message)
{
    public ErrorCode Code { get; } = code;
}

/// <summary>
/// Кадр: [u32 LE длина][UTF-8 JSON {"v":версия,"message":{...}}]. Длина проверяется до выделения
/// памяти, разбор строгий: лишние поля, числа вместо имён перечислений и чужая версия — ошибка.
/// </summary>
public static class Protocol
{
    public const int Version = 1;

    /// <summary>Запросы приложения крошечные.</summary>
    public const int MaxRequestBytes = 16 * 1024;

    /// <summary>Самое крупное сообщение службы — событие со списком файлов.</summary>
    public const int MaxResponseBytes = 2 * 1024 * 1024;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 16,
    };

    private sealed record Envelope(int V, IpcMessage Message);

    public static byte[] Encode(IpcMessage message, int maxBytes)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new Envelope(Version, message), Options);
        if (payload.Length > maxBytes)
            throw new IpcProtocolException(ErrorCode.BadMessage, $"Сообщение больше {maxBytes} байт.");
        var frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)payload.Length);
        payload.CopyTo(frame, 4);
        return frame;
    }

    public static IpcMessage Decode(ReadOnlyMemory<byte> payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = Options.MaxDepth });
            // Версию смотрим первой: в чужой версии поля могут быть другими.
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("v", out var v)
                || v.ValueKind != JsonValueKind.Number
                || !v.TryGetInt32(out var version))
                throw new IpcProtocolException(ErrorCode.BadMessage, "Нет версии протокола.");
            if (version != Version)
                throw new IpcProtocolException(ErrorCode.VersionMismatch, $"Версия протокола {version}, нужна {Version}.");

            return document.RootElement.Deserialize<Envelope>(Options)?.Message
                ?? throw new IpcProtocolException(ErrorCode.BadMessage, "Пустое сообщение.");
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            throw new IpcProtocolException(ErrorCode.BadMessage, "Сообщение не разобрано: " + ex.Message);
        }
    }

    public static async Task WriteAsync(Stream stream, IpcMessage message, int maxBytes, CancellationToken ct = default) =>
        // Flush не нужен и вреден: на канале он ждёт, пока другая сторона прочитает.
        await stream.WriteAsync(Encode(message, maxBytes), ct).ConfigureAwait(false);

    /// <returns>null, если другая сторона закрыла соединение между сообщениями.</returns>
    public static async Task<IpcMessage?> ReadAsync(
        Stream stream, int maxBytes, CancellationToken ct = default, TimeSpan? bodyTimeout = null)
    {
        var header = new byte[4];
        var got = await stream.ReadAtLeastAsync(header, 4, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        if (got == 0)
            return null;
        if (got < 4)
            throw new IpcProtocolException(ErrorCode.BadMessage, "Обрыв в длине сообщения.");

        var length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length == 0 || length > (uint)maxBytes)
            throw new IpcProtocolException(ErrorCode.BadMessage, $"Недопустимый размер сообщения: {length}.");

        var payload = new byte[length];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(bodyTimeout ?? TimeSpan.FromSeconds(10));
        try
        {
            await stream.ReadExactlyAsync(payload, timeout.Token).ConfigureAwait(false);
        }
        catch (EndOfStreamException)
        {
            throw new IpcProtocolException(ErrorCode.BadMessage, "Обрыв посреди сообщения.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IpcProtocolException(ErrorCode.BadMessage, "Сообщение не дошло вовремя.");
        }

        return Decode(payload);
    }
}
