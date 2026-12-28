using System.Runtime.InteropServices;

namespace PawsOff.App.Backend;

public enum HelloStatus
{
    Ok,
    /// <summary>Человек отказался, не успел или Windows не смогла спросить.</summary>
    Refused,
    /// <summary>Ключа больше нет: Hello сбросили.</summary>
    Gone,
    /// <summary>Windows не спрашивали: ещё идёт прошлая просьба.</summary>
    Busy,
}

public sealed record HelloResult(HelloStatus Status, byte[]? Bytes = null);

/// <summary>Ключ Windows Hello этого человека. Закрытая половина из Windows не выходит.</summary>
public interface IHello
{
    /// <summary>Настроен ли Hello в Windows.</summary>
    Task<bool> CanAsync();
    /// <returns>Открытый ключ, SubjectPublicKeyInfo.</returns>
    Task<HelloResult> CreateAsync(CancellationToken stop);
    /// <returns>Подпись RSA PKCS#1 с SHA-256.</returns>
    Task<HelloResult> SignAsync(byte[] data, CancellationToken stop);
    Task ForgetAsync();
}

/// <summary>
/// KeyCredentialManager без пакета Windows SDK: номера методов и IID взяты из Windows.Security.winmd,
/// первые шесть мест в таблице занимают IUnknown и IInspectable.
/// </summary>
public sealed class WindowsHello : IHello
{
    private const string KeyName = "Pawsoff";
    private const int NotFound = 2, WmClose = 0x10;
    // UserConsentVerifier и окно ключа рисует один и тот же системный процесс.
    private const string DialogClass = "Credential Dialog Xaml Host";
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(100);
    private static readonly Guid Manager = new("6aac468b-0ef1-4ce0-8290-4106da6a63b5"), Buffers = new("320b7e22-3cb0-4cdf-8663-1d28910065eb"),
        AsyncInfo = new("00000036-0000-0000-c000-000000000046");

    public Task<bool> CanAsync() => Task.Run(async () =>
    {
        try
        {
            using var manager = Factory("Windows.Security.Credentials.KeyCredentialManager", Manager);
            using var asking = Take(manager, 6);
            await WaitAsync(asking, null);
            return (Number(asking, 8) & 0xFF) != 0;
        }
        catch (Exception ex) when (IsWindows(ex))
        {
            return false;
        }
    });

    public Task<HelloResult> CreateAsync(CancellationToken stop) => TryAsync(async () =>
    {
        using var manager = Factory("Windows.Security.Credentials.KeyCredentialManager", Manager);
        using var name = new Text(KeyName);
        // Прежний ключ заменяем: о нём страж уже не помнит.
        using var asking = Take(manager, 8, name.Handle, 0);
        var (status, credential) = await ResultAsync(asking, stop);
        using (credential)
        {
            if (status != 0 || credential is null)
                return new(HelloStatus.Refused);
            using var key = Take(credential, 7);
            return new(HelloStatus.Ok, Read(key));
        }
    });

    public Task<HelloResult> SignAsync(byte[] data, CancellationToken stop) => TryAsync(async () =>
    {
        using var manager = Factory("Windows.Security.Credentials.KeyCredentialManager", Manager);
        using var name = new Text(KeyName);
        using var opening = Take(manager, 9, name.Handle);
        var (opened, credential) = await ResultAsync(opening, stop);
        using (credential)
        {
            if (opened != 0 || credential is null)
                return new(opened == NotFound ? HelloStatus.Gone : HelloStatus.Refused);
            using var buffer = Write(data);
            using var signing = Take(credential, 9, buffer.Handle);
            var (signed, signature) = await ResultAsync(signing, stop);
            using (signature)
                return signed == 0 && signature is not null ? new(HelloStatus.Ok, Read(signature))
                    : new(signed == NotFound ? HelloStatus.Gone : HelloStatus.Refused);
        }
    });

    public Task ForgetAsync() => Task.Run(async () =>
    {
        try
        {
            using var manager = Factory("Windows.Security.Credentials.KeyCredentialManager", Manager);
            using var name = new Text(KeyName);
            using var deleting = Take(manager, 10, name.Handle);
            await WaitAsync(deleting, null);
        }
        catch (Exception ex) when (IsWindows(ex))
        {
            // Ключа уже нет. Страж его в любом случае больше не примет.
        }
    });

    private static Task<HelloResult> TryAsync(Func<Task<HelloResult>> ask) => Task.Run(async () =>
    {
        try
        {
            return await ask();
        }
        catch (Exception ex) when (IsWindows(ex) || ex is OperationCanceledException)
        {
            return new(HelloStatus.Refused);
        }
    });

    private static bool IsWindows(Exception ex) => ex is COMException or UnauthorizedAccessException or InvalidOperationException
        or InvalidCastException or ArgumentException or NotImplementedException or DllNotFoundException or EntryPointNotFoundException;

    // KeyCredentialRetrievalResult и KeyCredentialOperationResult устроены одинаково: сам предмет и состояние.
    private static async Task<(int Status, Ref? Item)> ResultAsync(Ref asking, CancellationToken stop)
    {
        await WaitAsync(asking, stop);
        using var result = Take(asking, 8);
        var status = Number(result, 7);
        return (status, status == 0 ? Take(result, 6) : null);
    }

    /// <param name="stop">null: Windows ни о чём не спрашивает, ждать недолго.</param>
    private static async Task WaitAsync(Ref asking, CancellationToken? stop)
    {
        using var info = As(asking, AsyncInfo);
        // Чужой запрос, открытый раньше нашего, не трогаем.
        var (other, dialog, shown) = (Dialog(), (nint)0, false);
        while (true)
        {
            switch (Number(info, 7))
            {
                case 1:
                    return;
                case 2:
                    throw new OperationCanceledException();
                case 3:
                    Marshal.ThrowExceptionForHR(Number(info, 8));
                    throw new InvalidOperationException();
            }

            // Запрос принадлежит системному процессу и может открыться позади нашего окна.
            if (stop is not null && !shown && Dialog() is var found)
            {
                // Прежнее окно ушло. Следующее может получить тот же номер, и это уже наше.
                if (found != other)
                    other = 0;
                if (found != 0 && found != other)
                    (dialog, shown) = (found, SetForegroundWindow(found));
            }

            if (stop?.IsCancellationRequested == true)
            {
                Do(info, 9);
                // Отменённый запрос Windows оставляет на экране, и человек вводил бы PIN впустую.
                if (dialog != 0)
                    PostMessage(dialog, WmClose, 0, 0);
                throw new OperationCanceledException();
            }

            await Task.Delay(Tick);
        }
    }

    private static nint Dialog() => FindWindow(DialogClass, null) is var found && found != 0 && IsWindowVisible(found) ? found : 0;

    private sealed class Ref(nint handle) : IDisposable
    {
        public nint Handle { get; } = handle != 0 ? handle : throw new InvalidOperationException();
        public void Dispose() => Marshal.Release(Handle);
    }

    private sealed class Text : IDisposable
    {
        public nint Handle { get; }

        public Text(string text)
        {
            Marshal.ThrowExceptionForHR(WindowsCreateString(text, text.Length, out var handle));
            Handle = handle;
        }

        public void Dispose() => _ = WindowsDeleteString(Handle);
    }

    private static Ref Factory(string name, Guid iid)
    {
        using var text = new Text(name);
        Marshal.ThrowExceptionForHR(RoGetActivationFactory(text.Handle, iid, out var factory));
        return new(factory);
    }

    private static Ref As(Ref item, Guid iid)
    {
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(item.Handle, iid, out var other));
        return new(other);
    }

    private static unsafe void* Slot(Ref item, int slot) => (*(void***)item.Handle)[slot];

    private static unsafe Ref Take(Ref item, int slot)
    {
        nint result = 0;
        Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(item, slot))(item.Handle, &result));
        return new(result);
    }

    private static unsafe Ref Take(Ref item, int slot, nint argument)
    {
        nint result = 0;
        Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)Slot(item, slot))(item.Handle, argument, &result));
        return new(result);
    }

    private static unsafe Ref Take(Ref item, int slot, nint argument, int option)
    {
        nint result = 0;
        Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint, int, nint*, int>)Slot(item, slot))(item.Handle, argument, option, &result));
        return new(result);
    }

    private static unsafe int Number(Ref item, int slot)
    {
        var result = 0;
        Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, int*, int>)Slot(item, slot))(item.Handle, &result));
        return result;
    }

    private static unsafe void Do(Ref item, int slot) => _ = ((delegate* unmanaged[Stdcall]<nint, int>)Slot(item, slot))(item.Handle);

    private static unsafe Ref Write(byte[] data)
    {
        using var buffers = Factory("Windows.Security.Cryptography.CryptographicBuffer", Buffers);
        nint result = 0;
        fixed (byte* bytes = data)
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, uint, byte*, nint*, int>)Slot(buffers, 9))(buffers.Handle, (uint)data.Length, bytes, &result));
        return new(result);
    }

    private static unsafe byte[] Read(Ref buffer)
    {
        using var buffers = Factory("Windows.Security.Cryptography.CryptographicBuffer", Buffers);
        uint length = 0;
        byte* bytes = null;
        Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint, uint*, byte**, int>)Slot(buffers, 10))(buffers.Handle, buffer.Handle, &length, &bytes));
        try
        {
            return new Span<byte>(bytes, (int)length).ToArray();
        }
        finally
        {
            Marshal.FreeCoTaskMem((nint)bytes);
        }
    }

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(nint name, in Guid iid, out nint factory);
    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string text, int length, out nint handle);
    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(nint handle);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindow(string? name, string? title);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")]
    private static extern bool PostMessage(nint window, int message, nint first, nint second);
}
