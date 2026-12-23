using System.ComponentModel;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using PawsOff.Core;
using PawsOff.Ipc;

namespace PawsOff.Service;

/// <summary>
/// Аварийный выход, сторона службы: отдельный канал только для администраторов. Одно подключение
/// это одна попытка: пришла строка с ключом, в ответ идут строки отчёта, последняя OK или FAIL.
/// </summary>
public sealed class RecoveryServer(AccessGate access, Func<IReadOnlyList<string>> dismantle, Action<string> log)
{
    public const string PipeName = "PawsOff.recovery.v1";
    private static readonly TimeSpan WrongKeyDelay = TimeSpan.FromSeconds(1);

    /// <summary>Возвращает true, когда охрана снята и службе пора остановиться.</summary>
    public async Task<bool> RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Подключения по одному: ключ длинный, но и очередь из попыток ни к чему.
                await using var pipe = NamedPipeServerStreamAcl.Create(
                    PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 4096, 4096, PipeAcl.Create(administratorsOnly: true));
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                if (await ServeAsync(pipe, ct).ConfigureAwait(false))
                    return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                log("аварийный канал: " + ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false);
            }
        }

        return false;
    }

    private async Task<bool> ServeAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var key = await ReadLineAsync(pipe, limit.Token).ConfigureAwait(false);
        if (!access.State.HasRecoveryKey)
        {
            log("аварийный выход: ключ не создавался");
            await WriteAsync(pipe, "NOKEY\n", ct).ConfigureAwait(false);
            return false;
        }

        if (!access.CheckRecoveryKey(key))
        {
            log("аварийный выход: неверный ключ");
            await Task.Delay(WrongKeyDelay, ct).ConfigureAwait(false);
            await WriteAsync(pipe, "WRONG\n", ct).ConfigureAwait(false);
            return false;
        }

        log("аварийный выход: ключ верный, снимаю охрану");
        var problems = dismantle();
        foreach (var problem in problems)
            log("аварийный выход: " + problem);
        try
        {
            await WriteAsync(pipe, string.Concat(problems.Select(p => p.ReplaceLineEndings(" ") + "\n")) + (problems.Count == 0 ? "OK\n" : "FAIL\n"), ct)
                .ConfigureAwait(false);
            pipe.WaitForPipeDrain();
        }
        catch (IOException)
        {
            // Окно команды закрыли, но охрана уже снята.
        }

        return true;
    }

    private static async Task WriteAsync(Stream pipe, string text, CancellationToken ct) =>
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(text), ct).ConfigureAwait(false);

    private static async Task<string> ReadLineAsync(Stream pipe, CancellationToken ct)
    {
        var buffer = new byte[128];
        var got = 0;
        while (got < buffer.Length)
        {
            var read = await pipe.ReadAsync(buffer.AsMemory(got), ct).ConfigureAwait(false);
            if (read == 0)
                break;
            got += read;
            if (buffer[got - 1] == '\n')
                break;
        }

        return Encoding.UTF8.GetString(buffer, 0, got).Trim();
    }
}

/// <summary>
/// Аварийный выход, сторона человека: PawsOff.Service.exe --recover. Ключ в параметрах не принимаем:
/// их видят другие процессы, и они остаются в истории PowerShell.
/// </summary>
public static class RecoveryCommand
{
    private static string T(string ru, string en) => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru" ? ru : en;

    public static async Task<int> RunAsync(string service)
    {
        using (var user = WindowsIdentity.GetCurrent())
        {
            if (!new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))
            {
                Console.Error.WriteLine(T("Открой терминал от имени администратора и повтори.", "Open the terminal as administrator and try again."));
                return 1;
            }
        }

        Console.WriteLine(T(
            "Аварийный выход из Pawsoff. Охрана снимется совсем, данные программ вернутся на свои места.\nСначала закрой программы, которые охраняет Pawsoff: Telegram и другие.",
            "Pawsoff emergency exit. The guard is removed and program data goes back where it was.\nFirst close the programs Pawsoff guards: Telegram and others."));
        Console.Write(T("Ключ восстановления: ", "Recovery key: "));
        var key = Console.ReadLine() ?? "";
        if (!RecoveryKey.IsWellFormed(key))
        {
            Console.Error.WriteLine(T("В ключе опечатка: нужны 7 групп по 4 знака.", "The key has a typo: it is 7 groups of 4 characters."));
            return 1;
        }

        try
        {
            ServiceRecovery.StartForRecovery(service);
            await using var pipe = new NamedPipeClientStream(
                ".", RecoveryServer.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(TimeSpan.FromSeconds(20), CancellationToken.None).ConfigureAwait(false);
            PipeClient.VerifyServerIsSystem(pipe);
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(key + "\n")).ConfigureAwait(false);
            using var reader = new StreamReader(pipe, Encoding.UTF8);
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            while (await reader.ReadLineAsync(limit.Token).ConfigureAwait(false) is { } line)
            {
                switch (line)
                {
                    case "OK":
                        Console.WriteLine(T("Готово: охрана снята, данные на своих местах, служба больше не запускается сама.", "Done: the guard is removed, data is back, the service no longer starts by itself."));
                        return 0;
                    case "FAIL":
                        Console.Error.WriteLine(T("Охрана снята не полностью, смотри строки выше.", "The guard was not removed completely, see above."));
                        return 1;
                    case "WRONG":
                        Console.Error.WriteLine(T("Ключ не подошёл.", "Wrong key."));
                        return 1;
                    case "NOKEY":
                        Console.Error.WriteLine(T("Ключ восстановления в программе не создавали.", "No recovery key has been created."));
                        return 1;
                    default:
                        Console.WriteLine(line);
                        break;
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            // Канал закрыт для сетевых входов: по SSH и удалённому PowerShell охрану не снять.
            Console.Error.WriteLine(T("Команда работает только за самим компьютером, не через SSH или удалённый PowerShell.", "This command works only at the computer itself, not over SSH or remote PowerShell."));
            return 1;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or Win32Exception or OperationCanceledException)
        {
            Console.Error.WriteLine(ex.Message);
        }

        Console.Error.WriteLine(T("Служба не ответила. Перезагрузи компьютер и повтори.", "The service did not answer. Restart the computer and try again."));
        return 1;
    }
}
