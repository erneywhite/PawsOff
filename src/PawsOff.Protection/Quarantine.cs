using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using PawsOff.Core;

namespace PawsOff.Protection;

/// <summary>Завершает программу и убирает её файл в папку, доступную только SYSTEM.</summary>
internal static class Quarantine
{
    private static bool ProgramSigned(ProcessInfo info) => info.Publisher is not null;

    public static GuardActionResult Take(SafeProcessHandle process, ProcessInfo info, SafeProcessHandle[] tree, QuarantineStore store)
    {
        // Файл открываем, пока программа заморожена, и сверяем с образом процесса. Дальше работаем
        // только через описатель: иначе путь можно подменить ссылкой и служба унесла бы чужой файл.
        using var file = Native.CreateFile(info.ImagePath,
            Native.GenericRead | Native.Execute | Native.Synchronize | Native.Delete,
            Native.ShareRead | Native.ShareDelete, IntPtr.Zero, Native.OpenExisting, 0, IntPtr.Zero);
        var error = file.IsInvalid ? Marshal.GetLastWin32Error() : 0;
        var ours = !file.IsInvalid && ProgramIdentity.RunsFrom(process, file);

        // Пока программа жива: потом спросить будет не у кого.
        var owner = Processes.PersonOf(info.Pid, process);
        var killed = true;
        foreach (var handle in tree)
            killed &= Native.TerminateProcess(handle, 1);
        if (!killed)
            return new(false, "Часть процессов завершить не удалось.");
        // Сценарий читает чужой, подписанный интерпретатор: убрав его, мы сломали бы человеку Python или PowerShell.
        if (TheftSignsReader.IsRunner(info.ImagePath) && ProgramSigned(info))
            return GuardActionResult.Ok;
        if (!ours)
            return new(false, error == 0
                ? "Программа завершена, но файл на диске уже другой. Он не тронут."
                : $"Программа завершена, но её файл не открылся (ошибка {error}).");

        try
        {
            using (var source = new FileStream(file, FileAccess.Read, 0))
            {
                store.Put(source, info.ImagePath, owner);
                // Образ освобождается не сразу после завершения процесса.
                for (var i = 0; i < 40; i++)
                {
                    if (GuardedVolume.SetDisposition(file, true))
                        return GuardActionResult.Ok;
                    Thread.Sleep(50);
                }
            }

            return new(false, "Программа завершена, копия в карантине, но исходный файл не удалился.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(false, "Программа завершена, но файл не перенесён: " + ex.Message);
        }
    }
}
