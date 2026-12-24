using System.ComponentModel;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using PawsOff.Core;
using PawsOff.Ipc;

namespace PawsOff.Hosting;

/// <summary>
/// Аварийный выход, сторона службы: отдельный канал только для администраторов. Одно подключение
/// это одна попытка: пришла строка с ключом, в ответ идут строки отчёта, последняя OK или FAIL.
/// </summary>
public sealed class RecoveryServer(AccessGate access, Func<IReadOnlyList<string>> dismantle, Action<string> log, Func<string?>? leaveSafe = null)
{
    public const string PipeName = "PawsOff.recovery.v1";
    internal const string SafeLine = "SAFE ";
    private readonly PipeAddress _address = new(PipeName, name => log($"имя канала {name} занято, переехал на другое"));
    private static readonly TimeSpan WrongKeyDelay = TimeSpan.FromSeconds(1);

    /// <summary>Возвращает true, когда охрана снята и службе пора остановиться.</summary>
    public async Task<bool> RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Подключения по одному: ключ длинный, но и очередь из попыток ни к чему.
                await using var pipe = _address.Open(first: true, (name, _) => NamedPipeServerStreamAcl.Create(
                    name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 4096, 4096, PipeAcl.Create(administratorsOnly: true)));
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
        var safe = leaveSafe?.Invoke();
        foreach (var problem in problems)
            log("аварийный выход: " + problem);
        try
        {
            await WriteAsync(pipe, (safe is null ? "" : $"{SafeLine}{safe}\n") + string.Concat(problems.Select(p => p.ReplaceLineEndings(" ") + "\n")) + (problems.Count == 0 ? "OK\n" : "FAIL\n"), ct)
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
            "Аварийный выход из Pawsoff. Верну данные программ на прежние места и выключу охрану и автозапуск.\nСначала закрой программы, которые я охраняю: Telegram и другие.",
            "Pawsoff emergency exit. I will put program data back where it was and turn off protection and autostart.\nFirst close the programs I guard: Telegram and others."));
        Console.Write(T("Ключ восстановления: ", "Recovery key: "));
        var key = Console.ReadLine() ?? "";
        if (!RecoveryKey.IsWellFormed(key))
        {
            Console.Error.WriteLine(T("В ключе ошибка. В нём 7 групп по 4 знака: проверь его и запусти команду ещё раз.", "The key has a mistake. It is 7 groups of 4 characters: check it and run the command again."));
            return 1;
        }

        try
        {
            ServiceRecovery.StartForRecovery(service);
            await using var pipe = new NamedPipeClientStream(
                ".", PipeAddress.Find(RecoveryServer.PipeName), PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(TimeSpan.FromSeconds(20), CancellationToken.None).ConfigureAwait(false);
            try
            {
                PipeClient.VerifyServerIsSystem(pipe);
            }
            catch (UnauthorizedAccessException)
            {
                Console.Error.WriteLine(T("Вместо Pawsoff ответила другая программа. Ключ ей не отправлен. Перезагрузи компьютер и повтори.", "Another program answered instead of Pawsoff. The key was not sent. Restart the computer and try again."));
                return 1;
            }

            await pipe.WriteAsync(Encoding.UTF8.GetBytes(RecoveryKey.Normalize(key) + "\n")).ConfigureAwait(false);
            using var reader = new StreamReader(pipe, Encoding.UTF8);
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            while (await reader.ReadLineAsync(limit.Token).ConfigureAwait(false) is { } line)
            {
                switch (line)
                {
                    case "OK":
                        Console.WriteLine(T("Готово: охрана выключена, данные программ на прежних местах, сам я больше не запущусь.", "Done: protection is off, program data is back in place, I will not start by myself any more."));
                        return 0;
                    case "FAIL":
                        Console.Error.WriteLine(T("Охрана выключена, но получилось не всё, причины выше. Устрани их и запусти команду ещё раз.", "Protection is off, but not everything worked, see the reasons above. Fix them and run the command again."));
                        return 1;
                    case "WRONG":
                        Console.Error.WriteLine(T("Ключ не подошёл. Нужен последний, который прошёл проверку в Pawsoff.", "Wrong key. Use the latest one that was checked in Pawsoff."));
                        return 1;
                    case "NOKEY":
                        Console.Error.WriteLine(T("Ключ восстановления не создан, без него команда не сработает.", "There is no recovery key, and the command does not work without one."));
                        return 1;
                    case var _ when line.StartsWith(RecoveryServer.SafeLine, StringComparison.Ordinal):
                        Console.WriteLine(T(
                            $"Сейф я не расшифровываю, он остался здесь: {line[RecoveryServer.SafeLine.Length..]}\nКак его открыть, написано там же, в файле README Pawsoff.txt. Ключ восстановления не выбрасывай.",
                            $"I did not decrypt the safe, it is still here: {line[RecoveryServer.SafeLine.Length..]}\nHow to open it is written there, in README Pawsoff.txt. Keep the recovery key."));
                        break;
                    default:
                        Console.WriteLine(line);
                        break;
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            // Канал закрыт для сетевых входов: по SSH и удалённому PowerShell охрану не снять.
            Console.Error.WriteLine(T("Команда работает только за самим компьютером. Через SSH и удалённый PowerShell её не выполнить.", "This command works only at the computer itself. It cannot be run over SSH or remote PowerShell."));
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
