using System.Runtime.InteropServices;
using System.Text;

namespace PawsOff.Protection;

/// <summary>
/// Файлы, отображённые в процесс как код. Список берём у ядра (VirtualQueryEx), а не из PEB: его
/// процесс может подделать. Код, записанный в память без файла, так не увидеть.
/// </summary>
internal static class ModuleCheck
{
    /// <param name="Device">Том охраняемой папки, каким его видит ядро; null, если узнать не вышло.</param>
    internal sealed record Volume(string? Device, string Real, string View);

    /// <summary>
    /// Наши тома. Модуль из охраняемой папки (у браузеров такие есть) читаем прямо из хранилища: через свой же том мы
    /// ждали бы собственный поток.
    /// </summary>
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Volume> Volumes = [];

    /// <summary>
    /// Программу из охраняемой папки Windows называет по имени тома, «\Device\Volume{номер}\…». По такому пути не видно, что
    /// лежит она у пользователя: вора оттуда мы бы не заморозили. Возвращаем путь, каким его знает человек.
    /// </summary>
    internal static string UsualPath(string path) =>
        path.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase)
        && Volumes.Values.FirstOrDefault(v => v.Device is { } d && path.StartsWith(d + "\\", StringComparison.OrdinalIgnoreCase)) is { } ours
            ? ours.View + path[ours.Device!.Length..] : path;

    private const int ImageMemory = 0x1000000, Executable = 0x10 | 0x20 | 0x40 | 0x80;

    /// <param name="seen">Уже проверенные модули этого процесса.</param>
    /// <param name="plugins">Какие модули без подписи человек признал своими.</param>
    /// <param name="onlyFrom">Чья подпись годится в папках пользователя, кроме Microsoft; null, если любая.</param>
    /// <returns>Что не понравилось или null.</returns>
    public static string? Find(int pid, HashSet<string> seen, Plugins plugins, string? onlyFrom = null)
    {
        using var process = Processes.Open(pid, Native.ProcessQuery | Native.ProcessVmRead);
        if (process.IsInvalid)
            return "список модулей недоступен";

        var main = Processes.ImagePath(process);
        var last = IntPtr.Zero;
        var name = new StringBuilder(32768);
        long address = 0;
        while (Native.VirtualQueryEx(process, new IntPtr(address), out var info, Marshal.SizeOf<Native.MemoryInfo>()) != IntPtr.Zero)
        {
            address = info.Base.ToInt64() + info.Size.ToInt64();
            // Чтобы достать из чужого exe значок, Windows отображает его как образ, но без права на запуск. Это не
            // модуль: пока исполняемых страниц нет, кода оттуда не запустить.
            if (info.Type != ImageMemory || info.Allocation == last || (info.Protect & Executable) == 0)
                continue;
            last = info.Allocation;
            name.Clear();
            if (Native.GetMappedFileName(process, info.Allocation, name, name.Capacity) == 0)
                return "модуль без файла";
            var device = name.ToString();
            var key = info.Allocation + device;
            if (seen.Contains(key))
                continue;
            if ((Limited.Run("module " + device, ProgramIdentity.FileLimit, () => Suspicious(device, pid, plugins, onlyFrom), out var found, stranger: false) ? found : device) is { } bad
                && !string.Equals(bad, main, StringComparison.OrdinalIgnoreCase)) // сам exe уже проверен
                return bad;
            seen.Add(key);
        }

        return null;
    }

    // Подпись можно купить или взять чужой уязвимый модуль. Рядом с браузером, поставленным в профиль, таким не место.
    // Без UAC пользователь пишет везде, а в общих папках лежат драйверы и антивирусы: их не трогаем.
    // Издателям из каталога верим: «Захват игры» OBS кладёт свою dll в чужие окна, и браузер посреди эфира лишился бы данных.
    private static readonly HashSet<string> Known = [.. PawsOff.Core.Catalog.ProgramCatalog.Load().Where(e => e.Support == PawsOff.Core.Catalog.SupportState.Ready).Select(e => e.Publisher).OfType<string>()];

    internal static bool IsTrusted(string path, string? publisher, string? onlyFrom) => onlyFrom is null || publisher == onlyFrom || publisher is not null && Known.Contains(publisher)
        || publisher is "Microsoft Corporation" or "Microsoft Windows" || PawsOff.Core.ExeMask.IsForAll(path) || Signatures.InWindows(path);

    // Опасен файл без подписи в месте, куда пользователь может писать без прав администратора.
    internal static string? Suspicious(string device, int pid, Plugins plugins, string? onlyFrom = null)
    {
        var inside = Volumes.Values.FirstOrDefault(v => v.Device is { } d && device.StartsWith(d + "\\", StringComparison.OrdinalIgnoreCase));
        var path = inside is null ? @"\\?\GLOBALROOT" + device : inside.Real + device[inside.Device!.Length..];
        using var file = Native.CreateFile(path, Native.GenericRead, Native.ShareRead | Native.ShareDelete, IntPtr.Zero, Native.OpenExisting, 0, IntPtr.Zero);
        if (file.IsInvalid)
            return path;
        var buffer = new StringBuilder(32768);
        Native.GetFinalPathNameByHandle(file, buffer, buffer.Capacity, 0);
        var real = buffer.ToString().Replace(@"\\?\", "");
        // Без UAC у администратора полные права, и «может писать» выходит даже для System32. Её файлы подписаны
        // каталогом Windows, а положить туда каталог может только администратор.
        // Из охраняемой папки без подписи не пускаем никого, хранилище при этом закрыто и от пользователя.
        if (inside is not null)
            return Signatures.Embedded(file, real, out _) != 0 && !Signatures.InCatalog(file) && !plugins.Knows(file) ? inside.View + device[inside.Device!.Length..] : null;
        return Processes.UserWritable(real, pid) && (Signatures.Embedded(file, real, out var from) != 0 || !IsTrusted(real, from, onlyFrom)) && !Signatures.InCatalog(file) && !plugins.Knows(file) ? real : null;
    }
}
