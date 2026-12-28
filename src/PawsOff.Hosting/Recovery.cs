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
public sealed class RecoveryServer(AccessGate access, Func<IReadOnlyList<RecoveryProblem>> dismantle, Action<string> log,
    Func<(string Place, IReadOnlyList<RecoveryProblem> Problems)?>? leaveSafe = null, string title = "аварийный выход")
{
    public const string PipeName = "PawsOff.recovery.v1";
    internal const string SafeLine = "SAFE ", ProblemLine = "PROBLEM ";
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
            log($"{title}: ключ не создавался");
            await WriteAsync(pipe, "NOKEY\n", ct).ConfigureAwait(false);
            return false;
        }

        if (!access.CheckRecoveryKey(key))
        {
            log($"{title}: неверный ключ");
            await Task.Delay(WrongKeyDelay, ct).ConfigureAwait(false);
            await WriteAsync(pipe, "WRONG\n", ct).ConfigureAwait(false);
            return false;
        }

        log($"{title}: ключ верный");
        var problems = dismantle();
        var safe = leaveSafe?.Invoke();
        problems = [.. problems, .. safe?.Problems ?? []];
        foreach (var problem in problems)
            log($"{title}: {problem}");
        try
        {
            await WriteAsync(pipe, (safe is { } left ? $"{SafeLine}{left.Place}\n" : "") + string.Concat(problems.Select(p => $"{ProblemLine}{p.Line}\n"))
                + (problems.Any(p => p.Again) ? "FAIL\n" : "OK\n"), ct)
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

/// <summary>Отдать ключ службе, которая слушает аварийный канал.</summary>
public static class RecoveryPipe
{
    /// <returns>Канал, из которого идёт ответ; null, если на том конце не служба, и ключ ей не отправлен.</returns>
    public static async Task<NamedPipeClientStream?> SendAsync(string key)
    {
        var pipe = new NamedPipeClientStream(
            ".", PipeAddress.Find(RecoveryServer.PipeName), PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try
        {
            await pipe.ConnectAsync(TimeSpan.FromSeconds(20), CancellationToken.None).ConfigureAwait(false);
            if (!IsSystem(pipe))
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                return null;
            }

            await pipe.WriteAsync(Encoding.UTF8.GetBytes(RecoveryKey.Normalize(key) + "\n")).ConfigureAwait(false);
            return pipe;
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static bool IsSystem(NamedPipeClientStream pipe)
    {
        try
        {
            PipeClient.VerifyServerIsSystem(pipe);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>
/// Аварийный выход, сторона человека: PawsOff.Service.exe --recover. Ключ в параметрах не принимаем:
/// их видят другие процессы, и они остаются в истории PowerShell.
/// </summary>
public static class RecoveryCommand
{
    private static string T(string ru, string en) => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru" ? ru : en;

    private static string Say(RecoveryProblem p) => p.Kind switch
    {
        RecoveryTrouble.Kept => T(
            $"Папка не вернулась на место, её держит открытая программа: {p.Subject}\n  Закрой программу. Данные целы и пока лежат здесь: {p.Place}",
            $"This folder is not back in place, an open program is holding it: {p.Subject}\n  Close the program. The data is intact and for now it is here: {p.Place}"),
        RecoveryTrouble.Missing => T($"Не нашёл данные для папки {p.Subject}, они должны быть здесь: {p.Place}", $"No data found for the folder {p.Subject}, it should be here: {p.Place}"),
        RecoveryTrouble.OtherDisk => T(
            $"Данные лежат на другом диске, перенеси их сам: {p.Place}\n  Куда: {p.Subject}", $"The data is on another disk, move it yourself: {p.Place}\n  Where to: {p.Subject}"),
        RecoveryTrouble.Rights => T($"Папка на месте, но обычные права на неё не вернулись: {p.Subject}", $"The folder is in place, but its usual permissions are not back: {p.Subject}"),
        RecoveryTrouble.Settings => T($"Настройки охраны не записались: {p.Subject}", $"Protection settings were not saved: {p.Subject}"),
        RecoveryTrouble.Autostart => T($"Автозапуск службы не выключился: {p.Subject}", $"Autostart of this service was not turned off: {p.Subject}"),
        RecoveryTrouble.Frozen => T($"Программа осталась замороженной, заверши её в диспетчере задач: {p.Subject}", $"This program is still frozen, end it in Task Manager: {p.Subject}"),
        RecoveryTrouble.SafeCut => T(
            $"Сейф закрылся раньше, чем программа дописала файл: {p.Subject}\n  Он мог сохраниться не целиком. Если есть оригинал, скопируй его в сейф заново.",
            $"The safe locked before a program finished writing this file: {p.Subject}\n  It may be incomplete. If you have the original, copy it to the safe again."),
        RecoveryTrouble.SafeRights => T($"Права на папку сейфа не вернулись: {p.Subject}", $"Permissions on the safe folder are not back: {p.Subject}"),
        RecoveryTrouble.Unplaced => T(
            $"Настройки охраны испорчены, и я не знаю, откуда эта папка: {p.Subject}\n  Данные целы. Как забрать их вручную, написано в README проекта, раздел «Аварийный выход».",
            $"Protection settings are damaged and I don't know where this folder belongs: {p.Subject}\n  The data is intact. The project README explains how to take it out by hand, see \"Emergency exit\"."),
        _ => p.ToString(),
    };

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
            await using var pipe = await RecoveryPipe.SendAsync(key).ConfigureAwait(false);
            if (pipe is null)
            {
                Console.Error.WriteLine(T("Вместо Pawsoff ответила другая программа. Ключ ей не отправлен. Перезагрузи компьютер и повтори.", "Another program answered instead of Pawsoff. The key was not sent. Restart the computer and try again."));
                return 1;
            }

            Console.WriteLine(T("Проверяю ключ и снимаю охрану. Если в сейф сейчас пишут, подожду, поэтому может пройти минута.", "Checking the key and turning off protection. If something is being written to the safe, I will wait, so this can take a minute."));
            using var reader = new StreamReader(pipe, Encoding.UTF8);
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            while (await reader.ReadLineAsync(limit.Token).ConfigureAwait(false) is { } line)
            {
                switch (line)
                {
                    case "OK":
                        // Обычно ссылку убирает окно, но оно могло и не работать.
                        new SidebarLink().Sync(null, "", "");
                        new SafeMenu().Sync(null, "", "");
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
                    case var _ when line.StartsWith(RecoveryServer.ProblemLine, StringComparison.Ordinal):
                        Console.WriteLine(RecoveryProblem.Parse(line[RecoveryServer.ProblemLine.Length..]) is { } problem ? Say(problem) : line);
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
