using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using PawsOff.App.Views;
using PawsOff.Core;
using PawsOff.Ipc;

namespace PawsOff.App.Backend;

/// <summary>Прямая связь со стражем: PIN, ключ и всё о сейфе идут только сюда, мимо службы.</summary>
public sealed class PinClient(string pipeName, bool requireSystemServer, IHello? hello = null) : ISafeClient, IQuarantineClient, IDisposable
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1), AnswerTimeout = TimeSpan.FromSeconds(15),
        // Права на папку старого сейфа расставляются по одному файлу.
        LongTimeout = TimeSpan.FromMinutes(10);
    private static readonly string GuardPath = Path.Combine(AppContext.BaseDirectory, "Guard", "PawsOff.Guard.exe");

    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<IpcMessage?>> _asked = new();
    private volatile PipeClient? _client;
    private int _lastId;
    private readonly IHello _hello = hello ?? new WindowsHello();
    private volatile bool _helloOn;
    private CancellationTokenSource? _asking;

    public bool HelloOn => _helloOn;
    public event Action<bool>? HelloChanged;
    public event Action? HelloSigned;

    public event Action<AccessState>? AccessChanged;

    /// <summary>Служба просила снять охрану без PIN.</summary>
    public event Action? Alarmed;

    public event Action<SafeInfo?>? Changed;
    public event Action<SafeKnock>? Knocked;
    public event Action<IReadOnlyList<QuarantinedFile>?>? QuarantineChanged;

    public void Start() => _ = Task.Run(RunAsync);

    private async Task RunAsync()
    {
        var ct = _stop.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var client = await PipeClient.ConnectAsync(pipeName, requireSystemServer, ct: ct);
                // Канал с этим именем могла занять и взломанная служба: она тоже SYSTEM. Без прав администратора путь могут и не сказать,
                // а с ними отказ сам по себе подозрителен.
                var server = requireSystemServer ? ExePathClientVerifier.TryGetImagePath(client.ServerPid) : null;
                if (requireSystemServer && (server is not null || Environment.IsPrivilegedProcess)
                    && !GuardPath.Equals(server, StringComparison.OrdinalIgnoreCase))
                    throw new UnauthorizedAccessException("канал PIN открыл не страж");
                _client = client;
                await client.SendAsync(new SafeLanguage(Loc.IsWindowsRussian), ct);
                while (await client.ReadAsync(ct) is { } message)
                {
                    switch (message)
                    {
                        case GuardAlarm:
                            Alarmed?.Invoke();
                            break;
                        case PinAnswer answer:
                            AccessChanged?.Invoke(answer.Access);
                            Answer(answer.RequestId, answer);
                            break;
                        case HelloNonce nonce:
                            Answer(nonce.RequestId, nonce);
                            break;
                        case HelloNow now:
                            SetHello(now.On);
                            break;
                        case SafeAnswer answer:
                            Answer(answer.RequestId, answer);
                            break;
                        case QuarantineAnswer answer:
                            Answer(answer.RequestId, answer);
                            break;
                        case QuarantineNow now:
                            QuarantineChanged?.Invoke(now.Files);
                            break;
                        case SafeNow now:
                            Changed?.Invoke(now.Safe);
                            break;
                        case MarkNow now:
                            // У окна без полных прав метку прочитает любая программа, и подделке она станет известна.
                            if (!requireSystemServer || Environment.IsPrivilegedProcess)
                                PinMarkLine.Set(now.Mark);
                            break;
                        case SafeKnocked knocked:
                            Knocked?.Invoke(knocked.Knock);
                            break;
                    }
                }
            }
            catch (Exception)
            {
                // Стража нет или он перезапускается: пробуем снова.
            }

            if (_client is not null)
            {
                Changed?.Invoke(null);
                QuarantineChanged?.Invoke(null);
            }

            _client = null;
            PinMarkLine.Set(null);
            SetHello(false);
            foreach (var id in _asked.Keys)
                Answer(id, null);

            try
            {
                await Task.Delay(RetryDelay, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private void Answer(int id, IpcMessage? message)
    {
        if (_asked.TryRemove(id, out var waiting))
            waiting.TrySetResult(message);
    }

    private void SetHello(bool on)
    {
        if (_helloOn == on)
            return;
        _helloOn = on;
        HelloChanged?.Invoke(on);
    }

    public async Task<PinResult> AskAsync(Func<int, IpcMessage> message)
    {
        var (refused, answer) = await ConfirmAsync(message, AnswerTimeout);
        return refused ?? (answer is PinAnswer pin ? pin.Result : new(PinOutcome.Unavailable));
    }

    private async Task<SafeResult> AskSafeAsync(Func<int, IpcMessage> message, TimeSpan? limit = null)
    {
        var (refused, answer) = await ConfirmAsync(message, limit ?? AnswerTimeout);
        return refused is not null ? new(refused) : answer is SafeAnswer safe ? new(safe.Pin, safe.Problem) : SafeResult.Unavailable;
    }

    /// <summary>Отправить просьбу, а если её подтверждают через Hello, сначала подписать.</summary>
    /// <returns>Refused: до стража просьба не дошла.</returns>
    private async Task<(PinResult? Refused, IpcMessage? Answer)> ConfirmAsync(Func<int, IpcMessage> message, TimeSpan limit)
    {
        var id = Interlocked.Increment(ref _lastId);
        if (message(id) is not IConfirmed { Pin: HelloProof.Ask } request)
            return (null, await SendAsync(id, message(id), limit));
        var silent = false;
        (bool Sent, IpcMessage? Answer) done = default;
        // Одноразовые данные у стража одни на всё окно программы, и читает он по одному: пока на подписанную просьбу нет ответа, новых не просим.
        var signed = await WithPersonAsync(async stop =>
        {
            var ask = Interlocked.Increment(ref _lastId);
            if (await SendAsync(ask, new AskHello(ask), AnswerTimeout) is not HelloNonce nonce)
            {
                silent = true;
                return new(HelloStatus.Refused);
            }

            return await _hello.SignAsync(HelloProof.Data(nonce.Nonce, request), stop);
        }, async signature => done = (true, await SendAsync(id, request.With(HelloProof.Write(signature)), limit)));
        if (done.Sent)
            return (null, done.Answer);
        if (silent)
            return (new(PinOutcome.Unavailable), null);
        if (signed.Status != HelloStatus.Gone)
            return (new(signed.Status == HelloStatus.Busy ? PinOutcome.HelloBusy : PinOutcome.HelloRefused), null);
        await TurnHelloOffAsync();
        return (new(PinOutcome.HelloGone), null);
    }

    // Отвечает человек, а он может закрыть окно или отойти.
    /// <param name="then">Что сделать с ответом, пока никто другой не спрашивает.</param>
    private async Task<HelloResult> WithPersonAsync(Func<CancellationToken, Task<HelloResult>> ask, Func<byte[], Task>? then = null)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        stop.CancelAfter(HelloProof.Holds - AnswerTimeout);
        if (Interlocked.CompareExchange(ref _asking, stop, null) is not null)
            return new(HelloStatus.Busy);
        try
        {
            var result = await ask(stop.Token);
            // Окно закрыли в последний миг: человек передумал.
            if (stop.IsCancellationRequested)
                return new(HelloStatus.Refused);
            if (result is { Status: HelloStatus.Ok, Bytes: { } bytes })
            {
                HelloSigned?.Invoke();
                if (then is not null)
                    await then(bytes);
            }

            return result;
        }
        finally
        {
            _asking = null;
        }
    }

    public void DropHello()
    {
        try
        {
            _asking?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Как раз ответили.
        }
    }

    public Task<bool> CanHelloAsync() => _hello.CanAsync();

    public async Task<PinResult> TurnHelloOnAsync(string pin)
    {
        var started = await AskAsync(id => new StartHello(id, pin));
        if (started.Outcome != PinOutcome.Ok)
            return started;
        // Проверяем ключ сразу: иначе о том, что он не подписывает, узнали бы, когда понадобится.
        var key = await WithPersonAsync(async stop =>
        {
            if (await _hello.CreateAsync(stop) is not { Status: HelloStatus.Ok, Bytes: { } made } created)
                return new(HelloStatus.Refused);
            var data = RandomNumberGenerator.GetBytes(HelloProof.NonceSize);
            var signed = await _hello.SignAsync(data, stop);
            return signed is { Status: HelloStatus.Ok, Bytes: { } signature } && Fits(made, data, signature) ? created : new(HelloStatus.Refused);
        });
        return key is { Status: HelloStatus.Ok, Bytes: { } open } ? await AskAsync(id => new SetHello(id, open)) : new(key.Status == HelloStatus.Busy ? PinOutcome.HelloBusy : PinOutcome.HelloRefused);
    }

    private static bool Fits(byte[] key, byte[] data, byte[] signature)
    {
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportSubjectPublicKeyInfo(key, out _);
            return rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    public async Task<PinResult> TurnHelloOffAsync()
    {
        var result = await AskAsync(id => new SetHello(id, null));
        if (result.Outcome == PinOutcome.Ok)
            await _hello.ForgetAsync();
        return result;
    }

    public Task<SafeResult> CreateAsync(string pin, string key, string place, string view, bool old) =>
        AskSafeAsync(id => new CreateSafe(id, pin, key, place, view, old), LongTimeout);
    public Task<SafeResult> OpenAsync(string pin, int? minutes) => AskSafeAsync(id => new OpenSafe(id, pin, minutes));
    public Task<SafeResult> ExtendAsync(int minutes) => AskSafeAsync(id => new ExtendSafe(id, minutes));
    public Task<SafeResult> CloseAsync() => AskSafeAsync(id => new CloseSafe(id));
    public Task<SafeResult> CheckAsync(bool on) => AskSafeAsync(id => new CheckSafe(id, on));
    public Task<SafeResult> AllowAsync(string pin, string exe) => AskSafeAsync(id => new AllowInSafe(id, pin, exe));
    public Task<SafeResult> ForbidAsync(string exe) => AskSafeAsync(id => new ForbidInSafe(id, exe));
    public Task<SafeResult> ForgetAsync(string pin, string key) => AskSafeAsync(id => new ForgetSafe(id, pin, key), LongTimeout);

    public Task<SafeResult> RemoveEmptyAsync() => AskSafeAsync(id => new RemoveEmptySafe(id), LongTimeout);

    // Файл бывает большим, и диск, куда его кладут, тоже может не спешить.
    public Task<QuarantineResult> ReturnFileAsync(string pin, string id, string? folder, bool calm) =>
        AskQuarantineAsync(request => new ReturnFile(request, pin, id, folder, calm), LongTimeout);

    public Task<QuarantineResult> DeleteFileAsync(string id) => AskQuarantineAsync(request => new DeleteFile(request, id), AnswerTimeout);

    private async Task<QuarantineResult> AskQuarantineAsync(Func<int, IpcMessage> message, TimeSpan limit)
    {
        var (refused, answer) = await ConfirmAsync(message, limit);
        return refused is not null ? new(refused) : answer is QuarantineAnswer told ? new(told.Pin, told.Outcome) : new(new PinResult(PinOutcome.Unavailable));
    }

    /// <returns>null, если ответа нет.</returns>
    private async Task<IpcMessage?> SendAsync(int id, IpcMessage message, TimeSpan limit)
    {
        if (_client is not { } client)
            return null;
        var waiting = new TaskCompletionSource<IpcMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _asked[id] = waiting;
        try
        {
            await client.SendAsync(message, _stop.Token);
            return await waiting.Task.WaitAsync(limit, _stop.Token);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            return null;
        }
        finally
        {
            _asked.TryRemove(id, out _);
        }
    }

    public void Dispose() => _stop.Cancel();
}
