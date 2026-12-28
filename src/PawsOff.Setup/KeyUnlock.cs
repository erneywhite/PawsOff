using System.ComponentModel;
using System.Text;
using PawsOff.Core;
using PawsOff.Hosting;

namespace PawsOff.Setup;

public enum KeyOutcome
{
    Ok,
    Wrong,
    /// <summary>Ключ не создавали.</summary>
    NotSet,
    /// <summary>Ключ верный, но испорчены настройки охраны, и переустановка не поможет.</summary>
    Settings,
    Unavailable,
}

/// <summary>
/// Разрешение заменить файлы, когда свой страж не запускается. Ключ проверяет страж из распакованной папки: его запускаем
/// временной службой, потому что файл с ключом открыт только SYSTEM.
/// </summary>
public static class KeyUnlock
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    public static async Task<KeyOutcome> RunAsync(string source, string key, Action<string> log)
    {
        try
        {
            // Осталась от оборванной починки.
            ServiceControl.Remove(ServiceNames.Repair, Limit);
            ServiceControl.Create(ServiceNames.Repair, "Pawsoff Repair", Path.Combine(source, "Guard", "PawsOff.Guard.exe"), null, "--unlock", auto: false);
            try
            {
                ServiceControl.Launch(ServiceNames.Repair, Limit);
                await using var pipe = await RecoveryPipe.SendAsync(key).ConfigureAwait(false);
                if (pipe is null)
                {
                    log("на аварийном канале другая программа");
                    return KeyOutcome.Unavailable;
                }

                using var reader = new StreamReader(pipe, Encoding.UTF8);
                using var limit = new CancellationTokenSource(Limit);
                return await ReadAsync(reader, limit.Token).ConfigureAwait(false);
            }
            finally
            {
                ServiceControl.Remove(ServiceNames.Repair, Limit);
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or Win32Exception or SetupException or OperationCanceledException or UnauthorizedAccessException)
        {
            log("ключ не проверен: " + ex.Message);
            return KeyOutcome.Unavailable;
        }
    }

    public static async Task<KeyOutcome> ReadAsync(TextReader answer, CancellationToken ct)
    {
        while (await answer.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            switch (line)
            {
                case "OK":
                    return KeyOutcome.Ok;
                case "WRONG":
                    return KeyOutcome.Wrong;
                case "NOKEY":
                    return KeyOutcome.NotSet;
                case "FAIL":
                    return KeyOutcome.Settings;
            }
        }

        return KeyOutcome.Unavailable;
    }
}
