using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using PawsOff.Core;

namespace PawsOff.Protection;

/// <summary>Завершает программу и убирает её файл в папку, доступную только SYSTEM.</summary>
internal static class Quarantine
{
    private static bool ProgramSigned(ProcessInfo info) => info.Publisher is not null;

    public static GuardActionResult Take(SafeProcessHandle process, ProcessInfo info, SafeProcessHandle[] tree, string folder)
    {
        // Файл открываем, пока программа заморожена, и сверяем с образом процесса. Дальше работаем
        // только через описатель: иначе путь можно подменить ссылкой и служба унесла бы чужой файл.
        using var file = Native.CreateFile(info.ImagePath,
            Native.GenericRead | Native.Execute | Native.Synchronize | Native.Delete,
            Native.ShareRead | Native.ShareDelete, IntPtr.Zero, Native.OpenExisting, 0, IntPtr.Zero);
        var error = file.IsInvalid ? Marshal.GetLastWin32Error() : 0;
        var ours = !file.IsInvalid && ProgramIdentity.RunsFrom(process, file);

        var killed = true;
        foreach (var handle in tree)
            killed &= Native.TerminateProcess(handle, 1);
        if (!killed)
            return new(false, "Часть процессов завершить не удалось.");
        // Сценарий читает чужой, подписанный интерпретатор: убрав его, мы сломали бы человеку Python или PowerShell.
        if (TheftSignsReader.IsScriptHost(info.ImagePath) && ProgramSigned(info))
            return GuardActionResult.Ok;
        if (!ours)
            return new(false, error == 0
                ? "Программа завершена, но файл на диске уже другой. Он не тронут."
                : $"Программа завершена, но её файл не открылся (ошибка {error}).");

        try
        {
            var id = Guid.NewGuid().ToString("N");
            string hash;
            using (var source = new FileStream(file, FileAccess.Read, 0))
            {
                source.Position = 0;
                // Расширение .bin: из карантина ничего случайно не запустится.
                using (var target = new FileStream(Path.Combine(folder, id + ".bin"), FileMode.CreateNew))
                    source.CopyTo(target);
                source.Position = 0;
                hash = Convert.ToHexString(SHA256.HashData(source));
                File.WriteAllBytes(Path.Combine(folder, id + ".json"), JsonSerializer.SerializeToUtf8Bytes(
                    new { info.ImagePath, Sha256 = hash, Time = DateTimeOffset.Now, Size = source.Length }));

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
