using System.Runtime.InteropServices;
using System.Text;

namespace PawsOff.Protection;

/// <summary>
/// Файлы, отображённые в процесс как код. Список берём у ядра (VirtualQueryEx), а не из PEB: его
/// процесс может подделать. Код, записанный в память без файла, так не увидеть.
/// </summary>
internal static class ModuleCheck
{
    private const int ImageMemory = 0x1000000;

    /// <param name="seen">Уже проверенные модули этого процесса.</param>
    /// <param name="plugins">Какие модули без подписи человек признал своими.</param>
    /// <returns>Что не понравилось или null.</returns>
    public static string? Find(int pid, HashSet<string> seen, Plugins plugins)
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
            if (info.Type != ImageMemory || info.Allocation == last)
                continue;
            last = info.Allocation;
            name.Clear();
            if (Native.GetMappedFileName(process, info.Allocation, name, name.Capacity) == 0)
                return "модуль без файла";
            var device = name.ToString();
            var key = info.Allocation + device;
            if (seen.Contains(key))
                continue;
            if (Suspicious(@"\\?\GLOBALROOT" + device, pid, plugins) is { } bad
                && !string.Equals(bad, main, StringComparison.OrdinalIgnoreCase)) // сам exe уже проверен
                return bad;
            seen.Add(key);
        }

        return null;
    }

    // Опасен файл без подписи в месте, куда пользователь может писать без прав администратора.
    private static string? Suspicious(string path, int pid, Plugins plugins)
    {
        using var file = Native.CreateFile(path, Native.GenericRead, Native.ShareRead | Native.ShareDelete, IntPtr.Zero, Native.OpenExisting, 0, IntPtr.Zero);
        if (file.IsInvalid)
            return path;
        var buffer = new StringBuilder(32768);
        Native.GetFinalPathNameByHandle(file, buffer, buffer.Capacity, 0);
        var real = buffer.ToString().Replace(@"\\?\", "");
        return Processes.UserWritable(real, pid) && Signatures.Embedded(file, real, out _) != 0 && !plugins.Knows(file) ? real : null;
    }
}
