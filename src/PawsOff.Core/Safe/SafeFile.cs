using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace PawsOff.Core.Safe;

/// <summary>Зашифрованный файл на диске. Отдельно от <see cref="SafeFile"/>, чтобы в тестах обрывать запись посередине.</summary>
public interface ISafeBytes : IDisposable
{
    long Length { get; }
    int Read(long offset, Span<byte> buffer);
    void Write(long offset, ReadOnlySpan<byte> data);
    void SetLength(long length);
    void Flush();
}

public sealed class SafeDiskBytes(SafeFileHandle file) : ISafeBytes
{
    public long Length => RandomAccess.GetLength(file);

    public int Read(long offset, Span<byte> buffer)
    {
        var done = 0;
        while (done < buffer.Length && RandomAccess.Read(file, buffer[done..], offset + done) is > 0 and var read)
            done += read;
        return done;
    }

    public void Write(long offset, ReadOnlySpan<byte> data) => RandomAccess.Write(file, data, offset);
    public void SetLength(long length) => RandomAccess.SetLength(file, length);
    public void Flush() => RandomAccess.FlushToDisk(file);
    public void Dispose() => file.Dispose();
}

/// <summary>
/// Содержимое одного файла сейфа. На диске заголовок с ключом файла и блоки по 32 КиБ, у каждого свой nonce и своя
/// проверка: испорченный блок даёт ошибку чтения, соседние читаются. На открытый файл один такой объект, сколько бы
/// программ его ни держало: иначе они затирали бы друг другу блоки.
/// shortcut: блок переписываем на месте, и обрыв питания посреди записи портит до 32 КиБ. Нужен журнал, если это
/// начнёт случаться у людей.
/// </summary>
public sealed class SafeFile : IDisposable
{
    public const int Block = 32 * 1024;
    private const int Nonce = 12, Tag = 16, Extra = Nonce + Tag, Sealed = Block + Extra, Payload = 40, Header = Nonce + Payload + Tag;

    private readonly Lock _gate = new();
    private readonly SafeKey _key;
    private readonly ISafeBytes _bytes;
    private readonly byte[] _nonce = new byte[Nonce];
    private readonly byte[] _sealed = new byte[Sealed];
    // Последний прочитанный или записанный блок: читают и пишут кусками по 4 КиБ, а расшифровывать надо целиком.
    private readonly byte[] _plain = new byte[Block];
    private long _plainAt = -1;
    private int _plainSize;
    private AesGcm? _cipher;
    private long _length;
    // Сколько открытого текста есть на диске. Хвост до _length ещё не записан и читается нулями.
    private long _stored;

    /// <param name="bytes">Переходит к этому объекту вместе с обязанностью закрыть.</param>
    /// <exception cref="SafeDamagedException">Испорчен заголовок, без него не прочитать ничего.</exception>
    public SafeFile(ISafeBytes bytes, SafeKey key)
    {
        (_bytes, _key) = (bytes, key);
        var size = bytes.Length;
        // Питание пропало между созданием и первой записью: файл пустой, заголовок допишем.
        if (size > 0)
            ReadHeader();
        _length = _stored = PlainLength(size);
    }

    /// <summary>
    /// Размер содержимого по размеру файла на диске. Хвост короче, чем nonce с проверкой, не блок, а след оборванной записи.
    /// </summary>
    public static long PlainLength(long size)
    {
        var body = Math.Max(0, size - Header);
        return body / Sealed * Block + Math.Max(0, body % Sealed - Extra);
    }

    public static long SealedLength(long plain) => Header + plain / Block * Sealed + (plain % Block is > 0 and var rest ? rest + Extra : 0);

    public long Length
    {
        get
        {
            lock (_gate)
                return _length;
        }
    }

    /// <exception cref="SafeDamagedException">Блок испорчен.</exception>
    public int Read(long offset, Span<byte> buffer)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        lock (_gate)
        {
            var count = (int)Math.Clamp(_length - offset, 0, buffer.Length);
            for (var done = 0; done < count;)
            {
                var at = offset + done;
                var part = buffer[done..count];
                if (at >= _stored)
                {
                    part.Clear();
                    break;
                }

                Load(at / Block);
                var inside = (int)(at % Block);
                var size = Math.Min(part.Length, _plainSize - inside);
                _plain.AsSpan(inside, size).CopyTo(part);
                done += size;
            }

            return count;
        }
    }

    public void Write(long offset, ReadOnlySpan<byte> data)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (data.IsEmpty)
            return;
        lock (_gate)
        {
            EnsureHeader();
            FillTo(offset);
            Put(offset, data);
        }
    }

    /// <summary>
    /// Рост файла только запоминаем: Проводник при копировании сразу просит полный размер, и мы дважды записали бы все
    /// его гигабайты. Нули появятся на диске при записи дальше или в <see cref="Complete"/>. Место при этом занимаем
    /// сразу: оборвись копирование, незаписанный хвост не пройдёт проверку, а иначе файл молча остался бы короче.
    /// </summary>
    public void SetLength(long length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        lock (_gate)
        {
            if (length < _stored)
            {
                var block = length / Block;
                var rest = (int)(length % Block);
                if (rest > 0)
                {
                    Load(block);
                    _plainSize = rest;
                    Store(block);
                }
                else if (_plainAt >= block)
                {
                    Forget();
                }

                _bytes.SetLength(SealedLength(length));
                _stored = length;
            }

            // Неполный последний блок не трогаем: до следующей записи он перестал бы читаться, а в нём прежние данные.
            var size = SealedLength(length);
            if (length > _stored && _stored % Block == 0 || _bytes.Length > size)
            {
                EnsureHeader();
                _bytes.SetLength(size);
            }

            _length = length;
        }
    }

    /// <summary>Записать всё, что обещали. Звать, когда файл закрывает последняя программа.</summary>
    public void Complete()
    {
        lock (_gate)
        {
            EnsureHeader();
            FillTo(_length);
        }
    }

    public void Flush()
    {
        lock (_gate)
        {
            EnsureHeader();
            _bytes.Flush();
        }
    }

    private void FillTo(long end)
    {
        if (end <= _stored)
            return;
        var zeros = new byte[Block];
        while (_stored < end)
            Put(_stored, zeros.AsSpan(0, (int)Math.Min(Block - _stored % Block, end - _stored)));
    }

    // offset не дальше _stored: дыр между блоками не бывает.
    private void Put(long offset, ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            var block = offset / Block;
            var inside = (int)(offset % Block);
            var size = Math.Min(data.Length, Block - inside);
            // Блок закрываем целиком, старое содержимое не нужно. Так же лечится испорченный блок.
            var old = (int)Math.Clamp(_stored - block * Block, 0, Block);
            if (inside > 0 || size < old)
                Load(block);
            else
                (_plainAt, _plainSize) = (block, 0);
            data[..size].CopyTo(_plain.AsSpan(inside));
            _plainSize = Math.Max(_plainSize, inside + size);
            Store(block);
            offset += size;
            _stored = Math.Max(_stored, offset);
            _length = Math.Max(_length, _stored);
            data = data[size..];
        }
    }

    private void Load(long block)
    {
        if (_plainAt == block)
            return;
        Forget();
        var size = (int)Math.Clamp(_stored - block * Block, 0, Block);
        if (size > 0)
        {
            var data = _sealed.AsSpan(0, size + Extra);
            if (_bytes.Read(Header + block * Sealed, data) != data.Length)
                throw new SafeDamagedException($"Блок {block} обрывается");
            Span<byte> bound = stackalloc byte[8 + Nonce];
            Bind(bound, block);
            try
            {
                _cipher!.Decrypt(data[..Nonce], data[Nonce..^Tag], data[^Tag..], _plain.AsSpan(0, size), bound);
            }
            catch (AuthenticationTagMismatchException)
            {
                throw new SafeDamagedException($"Блок {block} испорчен");
            }
        }

        (_plainAt, _plainSize) = (block, size);
    }

    private void Store(long block)
    {
        var data = _sealed.AsSpan(0, _plainSize + Extra);
        Span<byte> bound = stackalloc byte[8 + Nonce];
        Bind(bound, block);
        RandomNumberGenerator.Fill(data[..Nonce]);
        _cipher!.Encrypt(data[..Nonce], _plain.AsSpan(0, _plainSize), data[Nonce..^Tag], data[^Tag..], bound);
        _plainAt = block;
        try
        {
            _bytes.Write(Header + block * Sealed, data);
        }
        catch
        {
            // Место кончилось: на диске осталось неизвестно что, а память помнит то, чего там нет.
            Forget();
            throw;
        }
    }

    // Номер блока и nonce файла: блоки не переставить местами и не взять из другого файла.
    private void Bind(Span<byte> bound, long block)
    {
        BinaryPrimitives.WriteInt64BigEndian(bound, block);
        _nonce.CopyTo(bound[8..]);
    }

    private void Forget()
    {
        CryptographicOperations.ZeroMemory(_plain);
        (_plainAt, _plainSize) = (-1, 0);
    }

    private void EnsureHeader()
    {
        if (_cipher is not null)
            return;
        Span<byte> payload = stackalloc byte[Payload], header = stackalloc byte[Header];
        // Первые 8 байт раньше были размером файла, теперь там всегда единицы.
        payload[..8].Fill(0xFF);
        RandomNumberGenerator.Fill(payload[8..]);
        RandomNumberGenerator.Fill(_nonce);
        _nonce.CopyTo(header);
        using (var master = new AesGcm(_key.Encryption, Tag))
            master.Encrypt(_nonce, payload, header[Nonce..^Tag], header[^Tag..]);
        _bytes.Write(0, header);
        _cipher = new AesGcm(payload[8..], Tag);
        CryptographicOperations.ZeroMemory(payload);
    }

    private void ReadHeader()
    {
        Span<byte> payload = stackalloc byte[Payload], header = stackalloc byte[Header];
        if (_bytes.Read(0, header) != Header)
            throw new SafeDamagedException("Заголовок файла обрывается");
        header[..Nonce].CopyTo(_nonce);
        try
        {
            using var master = new AesGcm(_key.Encryption, Tag);
            master.Decrypt(_nonce, header[Nonce..^Tag], header[^Tag..], payload);
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new SafeDamagedException("Заголовок файла испорчен");
        }

        _cipher = new AesGcm(payload[8..], Tag);
        CryptographicOperations.ZeroMemory(payload);
    }

    /// <summary>Закрывает без дозаписи: ошибке из <see cref="Complete"/> тут некуда деться.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            Forget();
            _cipher?.Dispose();
            _bytes.Dispose();
        }
    }
}
