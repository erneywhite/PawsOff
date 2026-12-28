using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using PawsOff.Core;

namespace PawsOff.Protection;

/// <summary>Папка карантина, доступная только SYSTEM: на каждый файл id.bin с содержимым и id.json со сведениями.</summary>
internal sealed class QuarantineStore(string folder, Action<string>? log = null, Func<SafeOwner, SafeAccessTokenHandle?>? token = null,
    Func<string, bool>? exists = null) : IQuarantine
{
    // Больше окну не показываем: список идёт одним сообщением.
    private const int MostFiles = 300, MostNames = 100;
    private const int FileExists = 80, AlreadyExists = 183, Virus = 225, VirusDeleted = 226;

    /// <summary>Вид записи на диске. Файлы 0.1.0 и 0.2.0 без <paramref name="Calm"/>, читать их надо тоже.</summary>
    /// <param name="Owner">
    /// SID того, у кого работала программа. null у записей прошлых версий и у программ, запущенных не человеком: они общие.
    /// </param>
    private sealed record Entry(string ImagePath, string Sha256, DateTimeOffset Time, long Size, bool Calm = false, string? Owner = null);

    private sealed record Kept(QuarantinedFile File, string? Owner);

    private readonly Lock _gate = new();
    private volatile IReadOnlyList<Kept>? _files;

    public event Action? Changed;

    public IReadOnlyList<QuarantinedFile> FilesOf(string? sid) =>
        [.. (_files ?? Load()).Where(f => IsFor(f.Owner, sid)).Take(MostFiles).Select(f => f.File)];

    // Файлы удалённой учётной записи показываем всем: иначе они остались бы на диске навсегда.
    private bool IsFor(string? owner, string? sid) => owner is null || owner == sid || !(exists ?? Processes.HasProfile)(owner);

    private string Body(string id) => Path.Combine(folder, id + ".bin");
    private string Card(string id) => Path.Combine(folder, id + ".json");

    /// <summary>Скопировать содержимое. Сам файл убирает <see cref="Quarantine.Take"/>.</summary>
    /// <param name="owner">Чей файл: SID или null, если ничей.</param>
    public void Put(Stream source, string path, string? owner)
    {
        var id = Guid.NewGuid().ToString("N");
        source.Position = 0;
        try
        {
            // Расширение .bin: из карантина ничего случайно не запустится.
            // Сразу после нас исходный файл удалят: копия должна пережить и внезапное выключение.
            using (var target = new FileStream(Body(id), FileMode.CreateNew))
            {
                source.CopyTo(target);
                target.Flush(flushToDisk: true);
            }

            source.Position = 0;
            var hash = Convert.ToHexString(SHA256.HashData(source));
            lock (_gate)
            {
                Write(id, new(path, hash, DateTimeOffset.Now, source.Length, Owner: owner));
                // Просили не замораживать, а он снова в карантине: человек передумал.
                foreach (var old in Load().Where(f => f.File.Returned && f.File.Sha256 == hash && (f.Owner is null || f.Owner == owner)))
                    Erase(old.File.Id);
            }
        }
        catch
        {
            // Исходный файл останется на месте, и числиться в карантине ему нельзя.
            Erase(id);
            throw;
        }

        Refresh();
    }

    private void Erase(string id)
    {
        Try(id, () => File.Delete(Card(id)));
        Try(id, () => File.Delete(Body(id)));
    }

    /// <summary>Сделать, а сбой записать в журнал службы.</summary>
    private bool Try(string id, Action step)
    {
        for (var i = 0; ; i++)
        {
            try
            {
                step();
                return true;
            }
            // Файл может ещё читать антивирус.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (i == 4)
                {
                    log?.Invoke($"карантин, {id}: {ex.Message}");
                    return false;
                }

                Thread.Sleep(50);
            }
        }
    }

    /// <summary>
    /// Убрать то, что осталось от оборванных записей. Звать до первого карантина: копия ложится раньше карточки.
    /// Копия без карточки ничего не хранит: пока карточки нет, исходный файл не удаляют.
    /// </summary>
    public void Sweep()
    {
        if (!Directory.Exists(folder))
            return;
        Try("уборка", () =>
        {
            foreach (var draft in Directory.GetFiles(folder, "*.json.new"))
                File.Delete(draft);
            foreach (var body in Directory.GetFiles(folder, "*.bin"))
            {
                var id = Path.GetFileNameWithoutExtension(body);
                // Карточка есть, но не читается: копию не трогаем.
                if (Guid.TryParseExact(id, "N", out _) && (!File.Exists(Card(id)) || Read(id) is { Calm: true }))
                    File.Delete(body);
            }
        });
    }

    // Через временный файл: оборванная запись не испортит карточку, без которой файл не вернуть.
    private void Write(string id, Entry entry)
    {
        var draft = Card(id) + ".new";
        using var file = new FileStream(draft, FileMode.Create, FileAccess.Write, FileShare.Read | FileShare.Delete);
        file.Write(JsonSerializer.SerializeToUtf8Bytes(entry));
        file.Flush(flushToDisk: true);
        File.Move(draft, Card(id), overwrite: true);
        // Исходный файл бывает на другом диске, и порядок записи между дисками никто не обещает.
        file.Flush(flushToDisk: true);
    }

    private Entry? Read(string id)
    {
        // Номер приходит по каналу и становится именем файла.
        if (!Guid.TryParseExact(id, "N", out _))
            return null;
        try
        {
            return JsonSerializer.Deserialize<Entry>(File.ReadAllBytes(Card(id))) is { ImagePath: not null, Sha256: not null } entry ? entry : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private IReadOnlyList<Kept> Load()
    {
        var files = new List<Kept>();
        try
        {
            foreach (var card in Directory.Exists(folder) ? Directory.GetFiles(folder, "*.json") : [])
            {
                var id = Path.GetFileNameWithoutExtension(card);
                // Нет ни содержимого, ни просьбы: осталось от оборванного удаления.
                if (Read(id) is { } entry && (File.Exists(Body(id)) || entry.Calm))
                    files.Add(new(new(id, entry.ImagePath, entry.Sha256, entry.Time, entry.Size, entry.Calm || !File.Exists(Body(id))), entry.Owner));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Invoke("карантин не читается: " + ex.Message);
        }

        return _files = [.. files.OrderByDescending(f => f.File.Time)];
    }

    private void Refresh()
    {
        Load();
        Changed?.Invoke();
    }

    /// <summary>
    /// Просил ли человек не замораживать программу с таким содержимым. Обманывать нас тут почти незачем:
    /// к файлам под охраной она всё равно не попадёт, только продолжит работать.
    /// </summary>
    public bool IsCalm(string path, int pid, SafeProcessHandle? process)
    {
        var wishes = (_files ?? Load()).Where(f => f.File.Returned).ToArray();
        if (wishes.Length == 0 || process is null)
            return false;
        // Просьба одного человека не касается остальных.
        var person = Processes.PersonOf(pid, process);
        var calm = wishes.Where(f => f.Owner is null || f.Owner == person).Select(f => f.File).ToArray();
        if (calm.Length == 0)
            return false;
        using var file = Native.CreateFile(path, Native.GenericRead | Native.Execute | Native.Synchronize,
            Native.ShareRead | Native.ShareDelete, IntPtr.Zero, Native.OpenExisting, 0, IntPtr.Zero);
        if (file.IsInvalid || !ProgramIdentity.RunsFrom(process, file))
            return false;
        using var body = new FileStream(file, FileAccess.Read, 0);
        var size = body.Length;
        if (calm.All(f => f.Size != size))
            return false;
        body.Position = 0;
        var hash = Convert.ToHexString(SHA256.HashData(body));
        return calm.Any(f => f.Sha256 == hash);
    }

    public QuarantineOutcome Return(SafeOwner owner, string id, string? place, bool calm)
    {
        QuarantineOutcome result;
        lock (_gate)
            result = Give(owner, id, place, calm);
        if (result.Problem is null)
            Refresh();
        return result;
    }

    private QuarantineOutcome Give(SafeOwner owner, string id, string? place, bool calm)
    {
        if (Read(id) is not { Calm: false } entry || !IsFor(entry.Owner, owner.Sid) || !File.Exists(Body(id)))
            return new(QuarantineProblem.Gone);
        place ??= Path.GetDirectoryName(entry.ImagePath);
        var name = Path.GetFileName(entry.ImagePath);
        // Путь к устройству обошёл бы обычный разбор имён.
        if (name.Length == 0 || place is null || !Path.IsPathFullyQualified(place) || place.StartsWith(@"\\?\", StringComparison.Ordinal) || place.StartsWith(@"\\.\", StringComparison.Ordinal))
            return new(QuarantineProblem.Place);
        try
        {
            string path;
            // Открываем со своими правами, а пишем с чужими.
            using (var body = new FileStream(Body(id), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (Convert.ToHexString(SHA256.HashData(body)) != entry.Sha256)
                    return new(QuarantineProblem.Damaged);
                body.Position = 0;
                using var user = (token ?? TokenOf)(owner);
                if (user is null)
                    return new(QuarantineProblem.Failed);
                // Папку на пути могли подменить ссылкой: с нашими правами файл лёг бы прямо в Windows.
                path = WindowsIdentity.RunImpersonated(user, () => Lay(body, place, name));
            }

            log?.Invoke($"из карантина вернулся {path}{(calm ? ", больше не замораживаю" : "")}");
            // Файл мог остаться от удалённой учётной записи: просьба теперь того, кто его вернул.
            var wish = entry with { ImagePath = path, Calm = true, Owner = entry.Owner is null ? null : owner.Sid };
            return new(null, path, Forgot: !TidyUp(id, calm ? wish : null));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            log?.Invoke($"{entry.ImagePath} из карантина не вернулся: {ex.Message}");
            return new((ex.HResult & 0xFFFF) is Virus or VirusDeleted ? QuarantineProblem.Virus
                : ex is UnauthorizedAccessException or DirectoryNotFoundException or DriveNotFoundException or ArgumentException or NotSupportedException
                ? QuarantineProblem.Place : QuarantineProblem.Failed);
        }
    }

    /// <summary>
    /// Убрать копию вернувшегося файла. Он уже на месте, поэтому сбой здесь только в журнал службы:
    /// скажи мы «не вышло», человек нажал бы ещё раз и получил бы второй файл.
    /// </summary>
    /// <param name="calm">Что оставить на память; null, если ничего.</param>
    /// <returns>false: оставить на память не вышло.</returns>
    private bool TidyUp(string id, Entry? calm)
    {
        // Сначала карточка: без неё или с просьбой в ней файл больше не числится в карантине.
        if (calm is not null && Try(id, () => Write(id, calm)))
        {
            Try(id, () => File.Delete(Body(id)));
            return true;
        }

        // Если кончилось место, копия его как раз освободит.
        Erase(id);
        return calm is null || Try(id, () => Write(id, calm));
    }

    /// <summary>Положить рядом, ничего не затирая.</summary>
    private static string Lay(Stream body, string place, string name)
    {
        for (var i = 1; ; i++)
        {
            var path = Path.Combine(place, i == 1 ? name : $"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}");
            FileStream target;
            try
            {
                if (Directory.Exists(path) && i < MostNames)
                    continue;
                target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) is FileExists or AlreadyExists && i < MostNames)
            {
                continue;
            }

            try
            {
                using (target)
                {
                    // Метка «скачано из интернета»: в карантин она не попала, а без неё Windows запустит файл не спросив.
                    Mark(path);
                    body.CopyTo(target);
                    target.Flush(flushToDisk: true);
                }
            }
            catch
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Важнее рассказать о первой ошибке.
                }

                throw;
            }

            return path;
        }
    }

    private static void Mark(string path)
    {
        try
        {
            File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", Encoding.ASCII);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // На флешке с FAT меток не бывает.
        }
    }

    private static SafeAccessTokenHandle? TokenOf(SafeOwner owner)
    {
        if (!Native.WTSQueryUserToken(owner.Session, out var user))
            return null;
        using (var identity = new WindowsIdentity(user.DangerousGetHandle()))
        {
            if (identity.User?.Value == owner.Sid)
                return user;
        }

        user.Dispose();
        return null;
    }

    public QuarantineOutcome Delete(string? sid, string id)
    {
        lock (_gate)
        {
            if (Read(id) is not { } entry || !IsFor(entry.Owner, sid))
                return new(QuarantineProblem.Gone);
            try
            {
                File.Delete(Body(id));
                File.Delete(Card(id));
                log?.Invoke($"из карантина удалён {entry.ImagePath}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log?.Invoke($"{entry.ImagePath} из карантина не удалился: {ex.Message}");
                return new(QuarantineProblem.Failed);
            }
        }

        Refresh();
        return new(null);
    }
}
