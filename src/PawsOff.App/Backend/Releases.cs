using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Cryptography;
using PawsOff.Core.Updates;

namespace PawsOff.App.Backend;

/// <summary>Скачанное не то, что подписал автор.</summary>
public sealed class ForgedReleaseException(string message) : Exception(message);

public interface IReleases
{
    /// <summary>Последний выпуск.</summary>
    /// <exception cref="ForgedReleaseException">Подпись не сошлась.</exception>
    Task<Release> LatestAsync(CancellationToken stop);

    /// <summary>Скачать установщик, сверить и открыть его. Возвращается, когда его закрыли.</summary>
    Task InstallAsync(Release release, IProgress<double> progress, Action started, CancellationToken stop);

    string Page { get; }

    /// <summary>Убрать скачанное. Пока установщик открыт, его файл занят, и папка останется до следующего раза.</summary>
    void Clean();
}

/// <summary>
/// Выпуски на GitHub. Ответу сервера не верим ни в чём: и номер версии, и хеш установщика берём из подписанного файла.
/// </summary>
/// <param name="folder">
/// Куда качать. Обычно это Program Files: программа без прав администратора не подменит файл между проверкой и запуском.
/// </param>
public sealed class Releases(string? root = null, string? folder = null, IReadOnlyList<string>? keys = null, Func<string, Process?>? run = null) : IReleases
{
    private const int MostText = 16 * 1024;

    // Адрес вшит при сборке: в проверочной сборке это свой сервер, а в готовой программе поменять его нечем.
    private readonly string _root = root ?? typeof(Releases).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().First(a => a.Key == "Releases").Value!;
    private readonly HttpClient _http = new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(15), PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
    {
        Timeout = Timeout.InfiniteTimeSpan,
        DefaultRequestHeaders = { { "User-Agent", "Pawsoff" } },
    };

    // Без прав администратора в Program Files не положить. Тогда спросит их сама Windows, когда откроем установщик.
    public static string Folder { get; } = Environment.IsPrivilegedProcess
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawsOff.Update")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PawsOff", "Update");
    private readonly string _folder = folder ?? Folder;

    public string Page => _root + "latest";

    public async Task<Release> LatestAsync(CancellationToken stop)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        for (var again = false; ; again = true)
        {
            var file = await ReadAsync("latest/download/" + Release.FileName, limit.Token).ConfigureAwait(false);
            var signature = await ReadAsync("latest/download/" + Release.SignatureName, limit.Token).ConfigureAwait(false);
            if (Release.Open(file, System.Text.Encoding.ASCII.GetString(signature), keys) is { } release)
                return release;
            // Между двумя запросами мог выйти новый выпуск, и подпись досталась от другого файла.
            if (again)
                throw new ForgedReleaseException("подпись выпуска не сошлась");
            await Task.Delay(TimeSpan.FromSeconds(1), limit.Token).ConfigureAwait(false);
        }
    }

    private async Task<byte[]> ReadAsync(string path, CancellationToken stop)
    {
        using var answer = await _http.GetAsync(_root + path, HttpCompletionOption.ResponseHeadersRead, stop).ConfigureAwait(false);
        answer.EnsureSuccessStatusCode();
        await using var stream = await answer.Content.ReadAsStreamAsync(stop).ConfigureAwait(false);
        var buffer = new byte[MostText + 1];
        var got = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, stop).ConfigureAwait(false);
        return got <= MostText ? buffer[..got] : throw new ForgedReleaseException(path + " слишком большой");
    }

    public async Task InstallAsync(Release release, IProgress<double> progress, Action started, CancellationToken stop)
    {
        Clean();
        if (Environment.IsPrivilegedProcess)
        {
            // Читать тоже незачем: открытый кем-то файл мы бы не убрали, и следующее обновление некуда было бы скачать.
            var security = new DirectorySecurity();
            security.SetSecurityDescriptorSddlForm("D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)");
            new DirectoryInfo(_folder).Create(security);
        }
        else
            Directory.CreateDirectory(_folder);
        var exe = Path.Combine(_folder, Release.SetupName);
        try
        {
            await DownloadAsync(release, exe, progress, stop).ConfigureAwait(false);
            Process? setup;
            // Пока файл открыт, его не подменить и не удалить, а запустить можно.
            await using (var held = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (held.Length < release.Size)
                    throw new IOException("установщик скачался не целиком");
                if (!Convert.ToHexString(await SHA256.HashDataAsync(held, stop).ConfigureAwait(false)).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new ForgedReleaseException("установщик не тот, что подписан");
                setup = (run ?? Run)(exe);
            }

            started();
            using (setup)
            {
                if (setup is not null)
                    await setup.WaitForExitAsync(stop).ConfigureAwait(false);
            }
        }
        finally
        {
            Clean();
        }
    }

    private async Task DownloadAsync(Release release, string exe, IProgress<double> progress, CancellationToken stop)
    {
        // По номеру версии, а не «последний»: пока качаем, мог выйти следующий, и хеш бы не сошёлся.
        using var answer = await _http.GetAsync($"{_root}download/v{release.Version}/{Release.SetupName}", HttpCompletionOption.ResponseHeadersRead, stop).ConfigureAwait(false);
        answer.EnsureSuccessStatusCode();
        await using var from = await answer.Content.ReadAsStreamAsync(stop).ConfigureAwait(false);
        await using var to = new FileStream(exe, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var buffer = new byte[128 * 1024];
        long done = 0;
        while (true)
        {
            // Сервер замолчал на минуту: дальше ждать нечего.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
            limit.CancelAfter(TimeSpan.FromMinutes(1));
            var read = await from.ReadAsync(buffer, limit.Token).ConfigureAwait(false);
            if (read == 0)
                return;
            if ((done += read) > release.Size)
                throw new ForgedReleaseException("установщик больше, чем подписан");
            await to.WriteAsync(buffer.AsMemory(0, read), stop).ConfigureAwait(false);
            progress.Report((double)done / release.Size);
        }
    }

    public void Clean()
    {
        try
        {
            if (Directory.Exists(_folder))
                Directory.Delete(_folder, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static Process? Run(string exe)
    {
        if (!Environment.IsPrivilegedProcess)
            return Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas", WorkingDirectory = Environment.SystemDirectory });
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Environment.SystemDirectory };
        // Мы с полными правами, а переменные пользователя может поменять любая его программа.
        var system = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        start.Environment.Clear();
        start.Environment["SystemRoot"] = start.Environment["windir"] = system;
        start.Environment["SystemDrive"] = Path.GetPathRoot(system)!.TrimEnd('\\');
        start.Environment["PATH"] = Environment.SystemDirectory;
        start.Environment["TEMP"] = start.Environment["TMP"] = Path.Combine(system, "Temp");
        return Process.Start(start);
    }
}
