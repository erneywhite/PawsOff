using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace PawsOff.Protection;

/// <summary>
/// Пока программа открыта, в её общую папку плагинов ничего не положить. Иначе новый плагин появился бы сразу после
/// проверки и загрузился в программу, которая уже прочитала свои секреты. Навсегда папку не закрываем: туда кладут
/// файлы установщики плагинов, и работают они при закрытой программе.
/// shortcut: файл, который успели отобразить в память на запись до проверки, так не удержать; решить вместе с сейфом.
/// </summary>
internal sealed class PluginLock(Action<string> log)
{
    private const int MostEntries = 20_000;
    private const InheritanceFlags All = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

    // Запрет, а не новый список прав: снять его можно, ничего не запоминая, даже после падения службы.
    // SYSTEM в «Пользователи» не входит, а человек входит и с полными правами.
    private static readonly FileSystemAccessRule Deny = new(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
        FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteExtendedAttributes | FileSystemRights.WriteAttributes
        | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership,
        All, PropagationFlags.None, AccessControlType.Deny);

    // Владелец может сменить права на свой файл всегда, если для него самого («OWNER RIGHTS») не сказано другого.
    private static readonly FileSystemAccessRule Owner = new(new SecurityIdentifier("S-1-3-4"),
        FileSystemRights.ReadPermissions, All, PropagationFlags.None, AccessControlType.Allow);

    private sealed class Held(SafeFileHandle handle)
    {
        // Пока он открыт, саму папку и те, что выше, не переименовать.
        public readonly SafeFileHandle Handle = handle;
        public readonly HashSet<string> Holders = [];
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Held> _held = new(StringComparer.OrdinalIgnoreCase);

    /// <returns>null, если папки закрыты, иначе путь, из-за которого поручиться за них нельзя.</returns>
    public string? Hold(string holder, IReadOnlyList<string> folders)
    {
        lock (_gate)
        {
            foreach (var folder in folders)
            {
                var path = folder;
                try
                {
                    if (!_held.TryGetValue(folder, out var held))
                        _held[folder] = held = new(Open(folder));
                    held.Holders.Add(holder);
                    Change(folder, close: true);
                    var entries = 0;
                    if (Settle(folder, ref path, ref entries))
                        continue;
                    log($"папка плагинов: не ручаюсь за {path}");
                    return path;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    log($"папка плагинов не закрылась: {path}: {ex.Message}");
                    return path;
                }
            }

            return null;
        }
    }

    /// <summary>Служба упала, а папка осталась закрытой: берём её обратно, чтобы было кому открыть.</summary>
    public void Adopt(string holder, IReadOnlyList<string> folders)
    {
        lock (_gate)
        {
            foreach (var folder in folders.Where(Directory.Exists))
            {
                try
                {
                    if (!_held.TryGetValue(folder, out var held))
                    {
                        if (!IsClosed(new DirectoryInfo(folder).GetAccessControl(AccessControlSections.Access)))
                            continue;
                        _held[folder] = held = new(Open(folder));
                    }

                    held.Holders.Add(holder);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    log($"папка плагинов: {folder}: {ex.Message}");
                }
            }
        }
    }

    /// <param name="when">Спрашиваем под блокировкой: программа могла запуститься снова.</param>
    public void Release(string holder, Func<bool>? when = null)
    {
        lock (_gate)
        {
            var mine = _held.Where(h => h.Value.Holders.Contains(holder)).ToArray();
            if (mine.Length == 0 || when?.Invoke() == false)
                return;
            foreach (var (folder, held) in mine)
            {
                if (held.Holders.Count == 1)
                {
                    try
                    {
                        Change(folder, close: false);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        log($"папка плагинов не открылась: {folder}: {ex.Message}");
                        continue;
                    }

                    held.Handle.Dispose();
                    _held.Remove(folder);
                }

                held.Holders.Remove(holder);
            }
        }
    }

    private static SafeFileHandle Open(string folder)
    {
        Create(folder);
        return SystemFolders.HoldParent(Path.Combine(folder, "x"));
    }

    // Нет папки: её мог бы создать вор, пока программа грузится.
    private static void Create(string folder)
    {
        if (Directory.Exists(folder))
            return;
        Create(Path.GetDirectoryName(folder) ?? throw new IOException($"Нет диска: {folder}"));
        using var parent = SystemFolders.HoldParent(folder);
        Directory.CreateDirectory(folder);
    }

    private static bool IsClosed(FileSystemSecurity security) =>
        Rules(security).Any(r => r.AccessControlType == AccessControlType.Deny && r.IdentityReference == Deny.IdentityReference && (r.FileSystemRights & Deny.FileSystemRights) == Deny.FileSystemRights);

    private static IEnumerable<FileSystemAccessRule> Rules(FileSystemSecurity security) =>
        security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>();

    // Вложенному Windows раздаёт права сама, в ссылки при этом не заходит.
    private static void Change(string folder, bool close)
    {
        var info = new DirectoryInfo(folder);
        var security = info.GetAccessControl(AccessControlSections.Access);
        foreach (var rule in new[] { Deny, Owner })
        {
            security.RemoveAccessRuleSpecific(rule);
            if (close)
                security.AddAccessRule(rule);
        }

        info.SetAccessControl(security);
    }

    // Свои права файла сильнее запрета, который пришёл от папки. Возвращаем такому обычные права этой папки.
    // Сверху вниз: в уже закрытой папке содержимое не подменить.
    private static bool Settle(string folder, ref string path, ref int entries)
    {
        foreach (var item in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
        {
            path = item.FullName;
            if (++entries > MostEntries)
                return false;
            var directory = item as DirectoryInfo;
            FileSystemSecurity security = directory is not null
                ? directory.GetAccessControl(AccessControlSections.Access) : ((FileInfo)item).GetAccessControl(AccessControlSections.Access);
            if (security.AreAccessRulesProtected || Rules(security).Any())
            {
                security.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
                foreach (var rule in Rules(security).ToArray())
                    security.RemoveAccessRuleSpecific(rule);
                if (directory is not null)
                    directory.SetAccessControl((DirectorySecurity)security);
                else
                    ((FileInfo)item).SetAccessControl((FileSecurity)security);
            }

            // Ссылка ведёт туда, где писать по-прежнему может кто угодно. Смотрим после прав: теперь её уже не поставить.
            item.Refresh();
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0 || (directory is not null && !Settle(item.FullName, ref path, ref entries)))
                return false;
        }

        return true;
    }
}
