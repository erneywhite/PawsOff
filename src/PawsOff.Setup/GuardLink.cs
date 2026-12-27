using PawsOff.Core;
using PawsOff.Hosting;
using PawsOff.Ipc;

namespace PawsOff.Setup;

/// <summary>Связь установщика со стражем. Пока она держится, разрешение заменить файлы действует.</summary>
public sealed class GuardLink : IDisposable
{
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(20),
        // Права возвращаются по одному файлу, а профиль браузера большой.
        LiftLimit = TimeSpan.FromMinutes(10);
    private readonly PipeClient _client;
    private readonly SemaphoreSlim _one = new(1, 1);
    private int _lastId;

    /// <summary>Личная метка человека. Известна после первого ответа.</summary>
    public int? Mark { get; private set; }

    private GuardLink(PipeClient client) => _client = client;

    /// <param name="guard">Чей это должен быть канал; null в тестах.</param>
    /// <returns>null, если страж не ответил за <paramref name="limit"/>.</returns>
    public static async Task<GuardLink?> ConnectAsync(string? guard, TimeSpan limit, Action<string>? log = null, string pipeName = PinServer.PipeName)
    {
        var until = Environment.TickCount64 + (long)limit.TotalMilliseconds;
        while (true)
        {
            try
            {
                var client = await PipeClient.ConnectAsync(pipeName, guard is not null, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                // Сюда пойдёт PIN: отдаём его только стражу из папки программы.
                if (guard is null || guard.Equals(ExePathClientVerifier.TryGetImagePath(client.ServerPid), StringComparison.OrdinalIgnoreCase))
                    return new(client);
                await client.DisposeAsync().ConfigureAwait(false);
                log?.Invoke("вместо стража отвечает другая программа");
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException or IpcProtocolException)
            {
                if (Environment.TickCount64 > until)
                    log?.Invoke("страж не отвечает: " + ex.Message);
            }

            if (Environment.TickCount64 > until)
                return null;
            await Task.Delay(200).ConfigureAwait(false);
        }
    }

    /// <returns>null, если связь пропала.</returns>
    public async Task<UpdateInfo?> AskAsync() => await SendAsync(id => new AskUpdate(id)).ConfigureAwait(false) as UpdateInfo;

    public async Task<PinResult> PrepareAsync(string pin) =>
        await SendAsync(id => new PrepareUpdate(id, pin)).ConfigureAwait(false) is PinAnswer answer ? answer.Result : new(PinOutcome.Unavailable);

    /// <summary>Файлы на месте, самозащиту пора вернуть.</summary>
    public async Task<bool> FinishAsync() => await SendAsync(id => new FinishUpdate(id)).ConfigureAwait(false) is not null;

    /// <returns>null, если связь пропала.</returns>
    public async Task<RemovalInfo?> AskRemovalAsync() => await SendAsync(id => new AskRemoval(id)).ConfigureAwait(false) as RemovalInfo;

    public async Task<PinResult> AllowRemovalAsync(string pin) =>
        await SendAsync(id => new AllowRemoval(id, pin)).ConfigureAwait(false) is PinAnswer answer ? answer.Result : new(PinOutcome.Unavailable);

    /// <summary>Снять охрану и вернуть папки.</summary>
    /// <returns>Что не вышло; null, если страж не ответил или отказал.</returns>
    public async Task<IReadOnlyList<RecoveryProblem>?> LiftAsync() =>
        await SendAsync(id => new LiftGuard(id), LiftLimit).ConfigureAwait(false) is GuardLifted { Problems: { } lines }
            ? [.. lines.Select(RecoveryProblem.Parse).OfType<RecoveryProblem>()] : null;

    private async Task<IpcMessage?> SendAsync(Func<int, IpcMessage> message, TimeSpan? patience = null)
    {
        await _one.WaitAsync().ConfigureAwait(false);
        try
        {
            using var limit = new CancellationTokenSource(patience ?? AnswerLimit);
            var id = ++_lastId;
            await _client.SendAsync(message(id), limit.Token).ConfigureAwait(false);
            while (await _client.ReadAsync(limit.Token).ConfigureAwait(false) is { } answer)
            {
                switch (answer)
                {
                    case MarkNow now:
                        Mark = now.Mark;
                        break;
                    case UpdateInfo info when info.RequestId == id:
                        return info;
                    case RemovalInfo info when info.RequestId == id:
                        return info;
                    case GuardLifted lifted when lifted.RequestId == id:
                        return lifted;
                    case PinAnswer pin when pin.RequestId == id:
                        return pin;
                }
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or IpcProtocolException)
        {
            return null;
        }
        finally
        {
            _one.Release();
        }
    }

    public void Dispose() => _client.DisposeAsync().AsTask().GetAwaiter().GetResult();
}
