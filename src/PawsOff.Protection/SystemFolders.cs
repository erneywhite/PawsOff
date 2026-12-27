using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PawsOff.Protection;

/// <summary>Папки, которыми распоряжается только SYSTEM, и ссылки на них из профиля пользователя.</summary>
public static class SystemFolders
{
    private const string SystemOnly = "O:SYG:SYD:P(A;OICI;FA;;;SY)";
    private const string UsersCanRead = "O:SYG:SYD:P(A;OICI;FA;;;SY)(A;OICI;0x1200a9;;;BU)";

    public static void EnsurePrivate(string path) => Ensure(path, SystemOnly);

    internal static void EnsureReadable(string path) => Ensure(path, UsersCanRead);

    // В ProgramData папку может создать любой: подложенную заранее своей не считаем.
    private static void Ensure(string path, string sddl)
    {
        var security = new DirectorySecurity();
        security.SetSecurityDescriptorSddlForm(sddl);
        var info = new DirectoryInfo(path);
        if (!info.Exists)
        {
            FileSystemAclExtensions.CreateDirectory(security, path);
            info.Refresh();
        }

        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Вместо папки ссылка: {path}");
        var owner = (SecurityIdentifier?)info.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
        if (owner is null || !(owner.IsWellKnown(WellKnownSidType.LocalSystemSid) || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)))
            throw new UnauthorizedAccessException($"Папку создал не администратор: {path}");

        // Без нужды права не трогаем: Windows раздаёт их всем вложенным файлам и зашла бы в работающие тома.
        if (Rules(info.GetAccessControl(AccessControlSections.Access)) != Rules(security))
            info.SetAccessControl(security);

        static string Rules(DirectorySecurity s)
        {
            var text = s.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            return s.AreAccessRulesProtected + text[text.IndexOf('(')..];
        }
    }

    /// <summary>Куда ведёт junction; null — это не он или пути нет.</summary>
    internal static string? LinkTarget(string path)
    {
        using var handle = OpenLink(path, 0x80, Native.ShareAll);
        return LinkTarget(handle);
    }

    private static string? LinkTarget(SafeFileHandle handle)
    {
        const uint getReparsePoint = 0x900A8, mountPoint = 0xA0000003;
        var data = new byte[16384];
        if (handle.IsInvalid || !Native.DeviceIoControl(handle, getReparsePoint, null, 0, data, data.Length, out _, IntPtr.Zero)
            || BitConverter.ToUInt32(data) != mountPoint)
            return null;
        var target = Encoding.Unicode.GetString(data, 16 + BitConverter.ToUInt16(data, 8), BitConverter.ToUInt16(data, 10));
        return target.StartsWith(@"\??\", StringComparison.Ordinal) ? target[4..] : target;
    }

    /// <summary>Создать папку там, где пишет кто угодно: через подложенную ссылку служба не пойдёт.</summary>
    internal static void CreateFolder(string folder)
    {
        if (Directory.Exists(folder))
            return;
        CreateFolder(Path.GetDirectoryName(folder) ?? throw new IOException($"Нет диска: {folder}"));
        using var parent = HoldParent(folder);
        Directory.CreateDirectory(folder);
    }

    internal static void CreateLink(string path, string target)
    {
        Directory.CreateDirectory(path);
        SetLink(path, target);
    }

    /// <summary>
    /// Ссылка, которую человек видит, а перенаправить не может. Иначе это сделала бы любая его программа, и он вводил бы PIN
    /// и сохранял файлы в чужой папке. Права ставим сразу при создании: открытое до них осталось бы открытым.
    /// </summary>
    internal static void CreateOwnLink(string path, string target, string userSid)
    {
        var security = new DirectorySecurity();
        security.SetSecurityDescriptorSddlForm(OwnLinkRights(userSid));
        FileSystemAclExtensions.CreateDirectory(security, path);
        SetLink(path, target);
    }

    private static string OwnLinkRights(string userSid) => $"O:SYG:SYD:P(A;;FA;;;SY)(A;;0x1200a9;;;{userSid})";

    /// <summary>
    /// Поставить такую ссылку и держать её. Ту, что ведёт куда надо, но открыта для перенаправления, меняем: её могла
    /// поставить программа человека, пока нас не было.
    /// </summary>
    internal static SafeFileHandle PlaceOwnLink(string path, string target, string userSid)
    {
        bool Leads() => string.Equals(LinkTarget(path), target, StringComparison.OrdinalIgnoreCase);
        if (Leads() && !IsOwnLink(path, userSid))
        {
            MarkLink(path, custom: false); // с отметкой Windows ссылку не удалит
            if (!RemoveLink(path, target))
                throw new IOException($"Ссылку держит другая программа: {path}");
        }

        if (!Leads())
            CreateOwnLink(path, target, userSid);
        var link = HoldLink(path, Native.ReadControl);
        // Между удалением и созданием на этом месте могли завести свою папку, и ссылкой стала бы она.
        if (string.Equals(LinkTarget(link), target, StringComparison.OrdinalIgnoreCase) && IsOwnLink(link, userSid))
            return link;
        link.Dispose();
        throw new IOException($"Ссылка ведёт не туда: {path}");
    }

    private static bool IsOwnLink(string path, string userSid)
    {
        using var link = HoldLink(path, Native.ReadControl);
        return IsOwnLink(link, userSid);
    }

    private static bool IsOwnLink(SafeFileHandle link, string userSid)
    {
        const uint ownerAndRights = 1 | 4;
        var bytes = new byte[65536];
        if (!Native.GetKernelObjectSecurity(link, ownerAndRights, bytes, bytes.Length, out _))
            throw new IOException("Не вижу прав ссылки", Native.LastError());
        return HasOwnLinkRights(new RawSecurityDescriptor(bytes, 0), userSid);
    }

    /// <summary>Одного владельца мало: ссылку с правами профиля тоже могла создать служба.</summary>
    internal static bool HasOwnLinkRights(RawSecurityDescriptor actual, string userSid)
    {
        static byte[] Rules(RawSecurityDescriptor d)
        {
            var bytes = new byte[d.DiscretionaryAcl?.BinaryLength ?? 0];
            d.DiscretionaryAcl?.GetBinaryForm(bytes, 0);
            return bytes;
        }

        var wanted = new RawSecurityDescriptor(OwnLinkRights(userSid));
        return actual.Owner == wanted.Owner && actual.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected) && Rules(actual).AsSpan().SequenceEqual(Rules(wanted));
    }

    /// <summary>Ссылка только на пустом месте: занять чужую папку, даже пустую, нельзя.</summary>
    /// <param name="born">Дата, с которой её увидят.</param>
    internal static void CreateNewLink(string path, string target, DateTimeOffset born)
    {
        if (!Native.CreateDirectory(path, IntPtr.Zero))
            throw new IOException($"Место занято: {path}", Native.LastError());
        try
        {
            SetLink(path, target);
        }
        catch (IOException)
        {
            Native.RemoveDirectory(path);
            throw;
        }

        using var handle = OpenLink(path, 0x100, Native.ShareAll);
        var time = (ulong)born.ToFileTime();
        var basic = new Native.BasicInfo { Created = time, Accessed = time, Written = time, Changed = time };
        if (!handle.IsInvalid)
            Native.SetBasicInfo(handle, 0, ref basic, Marshal.SizeOf<Native.BasicInfo>());
    }

    /// <summary>Снять ссылку, если она ведёт именно туда. Сверяем и удаляем через один описатель: подменить её между делом нельзя.</summary>
    internal static bool RemoveLink(string path, string target)
    {
        using var handle = OpenLink(path, Native.Delete | Native.ReadAttributes, Native.ShareAll);
        return !handle.IsInvalid && string.Equals(LinkTarget(handle), target, StringComparison.OrdinalIgnoreCase) && GuardedVolume.SetDisposition(handle, true);
    }

    /// <summary>Файл с размером, но без содержимого: места на диске он не займёт.</summary>
    internal static void MakeSparse(SafeFileHandle file) => Native.DeviceIoControl(file, 0x900C4, null, 0, null, 0, out _, IntPtr.Zero);

    internal static void SetLink(string path, string target)
    {
        const uint setReparsePoint = 0x900A4, mountPoint = 0xA0000003;
        var substitute = Encoding.Unicode.GetBytes(@"\??\" + target);
        var print = Encoding.Unicode.GetBytes(target);
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write(mountPoint);
            writer.Write((ushort)(8 + substitute.Length + 2 + print.Length + 2));
            writer.Write((ushort)0);
            writer.Write((ushort)0);
            writer.Write((ushort)substitute.Length);
            writer.Write((ushort)(substitute.Length + 2));
            writer.Write((ushort)print.Length);
            writer.Write(substitute);
            writer.Write((ushort)0);
            writer.Write(print);
            writer.Write((ushort)0);
        }

        var data = stream.ToArray();
        using var handle = OpenLink(path, 0x40000000, Native.ShareRead | Native.ShareWrite);
        if (handle.IsInvalid || !Native.DeviceIoControl(handle, setReparsePoint, data, data.Length, null, 0, out _, IntPtr.Zero))
            throw new IOException($"Ссылка не создалась: {path}", Native.LastError());
    }

    /// <summary>Без этой отметки на самой ссылке Проводник не станет искать в папке desktop.ini.</summary>
    /// <param name="hidden">Не показывать и тем, у кого включены скрытые файлы.</param>
    internal static void MarkLink(string path, bool custom, bool hidden = false) =>
        Native.SetFileAttributes(path, (uint)(FileAttributes.Directory | (custom ? FileAttributes.ReadOnly : 0)
            | (hidden ? FileAttributes.Hidden | FileAttributes.System : 0)));

    /// <summary>Пока описатель открыт, ссылку нельзя ни удалить, ни переименовать.</summary>
    /// <summary>Папка тома, какой её видит ядро: так оно называет файлы, загруженные как код.</summary>
    internal static string? DevicePath(string folder)
    {
        const int backupSemantics = 0x02000000, deviceName = 2;
        using var handle = Native.CreateFile(folder, Native.ReadAttributes, Native.ShareRead | Native.ShareWrite | Native.ShareDelete, IntPtr.Zero, Native.OpenExisting, backupSemantics, IntPtr.Zero);
        var buffer = new System.Text.StringBuilder(32768);
        return !handle.IsInvalid && Native.GetFinalPathNameByHandle(handle, buffer, buffer.Capacity, deviceName) > 0 ? buffer.ToString().TrimEnd('\\') : null;
    }

    /// <summary>
    /// Имя, под которым том знает Windows: «Volume{номер}\». Ссылку на него Проводник считает отдельным диском,
    /// со своей корзиной, а ссылку на папку тома частью диска C.
    /// </summary>
    internal static string? VolumeName(string folder)
    {
        if (DevicePath(folder) is not { } device)
            return null;
        var (name, target) = (new StringBuilder(64), new StringBuilder(1024));
        var search = Native.FindFirstVolume(name, name.Capacity);
        if (search == -1)
            return null;
        try
        {
            do
            {
                var known = name.ToString()[4..];
                if (Native.QueryDosDevice(known.TrimEnd('\\'), target, target.Capacity) > 0 && target.ToString().Equals(device, StringComparison.OrdinalIgnoreCase))
                    return known;
            }
            while (Native.FindNextVolume(search, name, name.Capacity));
            return null;
        }
        finally
        {
            Native.FindVolumeClose(search);
        }
    }

    internal static SafeFileHandle HoldLink(string path, uint more = 0)
    {
        var handle = OpenLink(path, 1 | more, Native.ShareRead | Native.ShareWrite);
        return handle.IsInvalid ? throw new IOException($"Ссылка не удержана: {path}", Native.LastError()) : handle;
    }

    /// <summary>
    /// Держит папку, в которой служба что-то меняет: она в профиле, и пока мы работаем, её саму или папку выше
    /// могли бы подменить ссылкой в чужое место.
    /// </summary>
    internal static SafeFileHandle HoldParent(string path)
    {
        var parent = Path.GetDirectoryName(path) ?? throw new IOException($"Нет папки выше: {path}");
        // Одного права на чтение атрибутов мало: такое открытие не мешает переименовать папку.
        var handle = OpenLink(@"\\?\" + parent, 1 | Native.ReadAttributes, Native.ShareRead | Native.ShareWrite);
        if (handle.IsInvalid)
            throw new IOException($"Не открывается: {parent}", Native.LastError());
        if (VaultTake.IsPlainFolder(handle) && string.Equals(VaultTake.FinalPath(handle), Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent)), StringComparison.OrdinalIgnoreCase))
            return handle;
        handle.Dispose();
        throw new IOException($"Это не обычная папка: {parent}");
    }

    private static SafeFileHandle OpenLink(string path, uint access, uint share) =>
        Native.CreateFile(path, access, share, IntPtr.Zero, Native.OpenExisting, Native.BackupSemantics | Native.OpenReparsePoint, IntPtr.Zero);
}
