using System.Security.AccessControl;
using System.Security.Principal;

namespace PawsOff.Protection;

/// <summary>Возвращает папку программы на её место, как было до охраны. Том к этому времени уже снят.</summary>
public static class VaultRestore
{
    /// <param name="wasTaken">Папка точно побывала в хранилище. Если она уже на месте, прошлый возврат оборвался, и права
    /// могли вернуться не всем файлам: раздаём ещё раз.</param>
    /// <returns>null, если всё на месте, иначе что помешало.</returns>
    public static string? Run(string real, string view, string mount, bool wasTaken = false)
    {
        var linked = string.Equals(SystemFolders.LinkTarget(view), mount, StringComparison.OrdinalIgnoreCase);
        if (!Directory.Exists(real))
            return !Directory.Exists(view) || linked ? $"Нет папки с данными: {real}" : wasTaken ? GiveBack(view) : null;
        if (!string.Equals(Path.GetPathRoot(real), Path.GetPathRoot(view), StringComparison.OrdinalIgnoreCase))
            return $"Данные на другом диске, перенеси вручную: {real}";

        Microsoft.Win32.SafeHandles.SafeFileHandle held;
        try
        {
            held = SystemFolders.HoldParent(view);
        }
        catch (IOException ex)
        {
            return $"Папка не вернулась на место ({ex.Message}), данные лежат здесь: {real}";
        }

        using var parent = held;
        try
        {
            // RemoveDirectory убирает только саму ссылку. Чужую папку на этом месте отодвигаем, не удаляя.
            if (linked)
            {
                SystemFolders.MarkLink(view, custom: false); // с отметкой Windows ссылку не удалит
                Native.RemoveDirectory(view);
            }
            else if (Native.GetFileAttributes(view) != Native.InvalidAttributes)
                Directory.Move(view, $"{view}.foreign-{DateTime.Now:yyyyMMdd-HHmmss}");
            Move(real, view);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (linked && !Directory.Exists(view))
                SystemFolders.CreateLink(view, mount);
            return $"Папка не вернулась на место ({ex.Message}), данные лежат здесь: {real}";
        }

        return GiveBack(view);
    }

    private static string? GiveBack(string view)
    {
        try
        {
            // Ссылка увела бы нас раздавать права в чужое место. Пока описатель открыт, папку не подменить.
            using var parent = SystemFolders.HoldParent(view);
            using var folder = SystemFolders.HoldLink(view);
            if (File.GetAttributes(view).HasFlag(FileAttributes.ReparsePoint)
                || !string.Equals(VaultTake.FinalPath(folder), Path.GetFullPath(view), StringComparison.OrdinalIgnoreCase))
                return $"На месте папки ссылка в другое место, права не раздаю: {view}";
            Inherit(view);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return $"Папка на месте, но права на неё не вернулись ({ex.Message}): {view}";
        }
    }

    // После снятия тома его описатели закрываются не мгновенно.
    private static void Move(string from, string to)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var folder = VaultTake.Open(from, Native.Delete | Native.ReadAttributes | Native.Synchronize);
                VaultTake.Rename(folder, to);
                if (string.Equals(VaultTake.FinalPath(folder), Path.GetFullPath(to), StringComparison.OrdinalIgnoreCase))
                    return;
                VaultTake.Rename(folder, from);
                throw new UnauthorizedAccessException($"папку увели в другое место: {to}");
            }
            catch (IOException) when (attempt < 10)
            {
                Thread.Sleep(300);
            }
        }
    }

    // Обычные права профиля: свои правила папки убираем, Windows раздаёт родительские всему содержимому.
    private static void Inherit(string path)
    {
        var info = new DirectoryInfo(path);
        var security = info.GetAccessControl(AccessControlSections.Access);
        security.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
        foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)))
            security.RemoveAccessRuleSpecific(rule);
        info.SetAccessControl(security);
    }
}
