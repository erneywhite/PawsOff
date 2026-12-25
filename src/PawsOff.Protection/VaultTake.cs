using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PawsOff.Protection;

/// <summary>
/// Забирает папку программы в хранилище: переносит в пределах диска и закрывает от всех, кроме SYSTEM.
/// Папкой до этого распоряжался пользователь, а с ним и любой вор, поэтому каждый шаг идёт по уже
/// открытому описателю: подложенная ссылка увела бы службу в чужое место.
/// </summary>
internal static class VaultTake
{
    private const uint Owner = 1, Group = 2, Dacl = 4;

    // Права помечены унаследованными: при возврате папки Windows сама заменит их обычными.
    private static readonly byte[] File = Bytes("O:SYG:SYD:AI(A;ID;FA;;;SY)");
    private static readonly byte[] Folder = Bytes("O:SYG:SYD:AI(A;OICIID;FA;;;SY)");
    private static readonly byte[] Root = Bytes("O:SYG:SYD:P(A;OICI;FA;;;SY)");

    /// <summary>Папка хранилищ на дисках, кроме системного.</summary>
    public const string OtherDrives = "PawsOffVaults";

    /// <summary>Где хранить данные с этого места. Перенос в пределах диска мгновенный и не бывает наполовину.</summary>
    /// <returns>null, если на диске нельзя закрыть папку.</returns>
    public static string? Place(string view, string id, string data)
    {
        // Сетевая папка: буквы диска у неё нет, и DriveInfo на ней падает.
        if (Path.GetPathRoot(view) is not { Length: 3 } root)
            return null;
        if (new DriveInfo(root) is not { DriveType: DriveType.Fixed, IsReady: true, DriveFormat: "NTFS" })
            return null;
        var vaults = string.Equals(root, Path.GetPathRoot(data), StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(data, "vaults") : Path.Combine(root, OtherDrives);
        var free = Path.Combine(vaults, id);
        // Имя могло остаться от прошлого раза, когда папку не удалось вернуть. Чужие данные не трогаем.
        for (var i = 2; Directory.Exists(free); i++)
            free = Path.Combine(vaults, $"{id}-{i}");
        return free;
    }

    /// <exception cref="IOException">Папку кто-то держит или это не та папка. Она осталась на месте.</exception>
    public static void Run(string view, string real)
    {
        SystemFolders.EnsurePrivate(Path.GetDirectoryName(real)!);
        using var restore = new RestorePrivilege();
        using (var folder = Open(view, Native.Delete | Native.ReadAttributes | Native.Synchronize))
        {
            if (!IsPlainFolder(folder) || !string.Equals(FinalPath(folder), Path.GetFullPath(view), StringComparison.OrdinalIgnoreCase))
                throw new IOException($"Это не обычная папка: {view}");
            Rename(folder, real);
        }

        Seal(real);
    }

    /// <summary>
    /// Сверху вниз: закрытую папку уже не подменить, поэтому к тому, что внутри, идём только после неё.
    /// В ссылки не заходим.
    /// </summary>
    public static void Seal(string path)
    {
        using var restore = new RestorePrivilege();
        Seal(path, Root);
    }

    // С ней служба меняет права даже там, где её не ждали. Включаем только на время переноса.
    private sealed class RestorePrivilege : IDisposable
    {
        private const int Id = 18;
        private static readonly Lock Gate = new();
        private static int _users;

        public RestorePrivilege()
        {
            lock (Gate)
            {
                if (_users++ == 0)
                    Native.RtlAdjustPrivilege(Id, true, false, out _);
            }
        }

        public void Dispose()
        {
            lock (Gate)
            {
                if (--_users == 0)
                    Native.RtlAdjustPrivilege(Id, false, false, out _);
            }
        }
    }

    /// <summary>
    /// Права на папку сейфа. Человеку чтение, чтобы работали его резервные копии: внутри шифротекст. Всё он получает, когда
    /// сейф отпускаем, и тогда идём снизу вверх: в отданной папке он (или вирус) сразу подложил бы ссылку в чужое место, а
    /// мы идём по путям. Саму папку сейфа при этом должен держать тот, кто зовёт.
    /// </summary>
    /// <returns>Первая найденная внутри ссылка или null.</returns>
    public static string? Share(string path, string sid, bool full)
    {
        using var restore = new RestorePrivilege();
        var (owner, rights) = full ? (sid, "FA") : ("SY", "0x1200a9");
        var folder = Bytes($"O:{owner}G:SYD:AI(A;OICIID;FA;;;SY)(A;OICIID;{rights};;;{sid})");
        var top = Bytes($"O:{owner}G:SYD:P(A;OICI;FA;;;SY)(A;OICI;{rights};;;{sid})");
        var file = Bytes($"O:{owner}G:SYD:AI(A;ID;FA;;;SY)(A;ID;{rights};;;{sid})");
        if (!full)
            return Share(path, top, folder, file);
        IOException? failed = null;
        GiveUp(path, top, folder, file, ref failed);
        return failed is null ? null : throw failed;
    }

    // Один упрямый файл не причина оставить человека без остальных.
    private static void GiveUp(string path, byte[]? root, byte[] folder, byte[] file, ref IOException? failed)
    {
        try
        {
            using var handle = Open(path, Native.WriteDac | Native.WriteOwner | Native.ReadControl | Native.ReadAttributes);
            if (!Native.GetFileInformationByHandle(handle, out var info))
                throw new IOException($"Не вижу, что это: {path}", Native.LastError());
            var attributes = (FileAttributes)info.Attributes;
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
                return;
            var isFolder = attributes.HasFlag(FileAttributes.Directory);
            if (isFolder)
                foreach (var child in Directory.EnumerateFileSystemEntries(@"\\?\" + path, "*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
                    GiveUp(child[4..], null, folder, file, ref failed);
            if (!Native.SetKernelObjectSecurity(handle, Owner | Group | Dacl, root ?? (isFolder ? folder : file)))
                throw new IOException($"Права не поставились: {path}", Native.LastError());
        }
        catch (IOException ex)
        {
            failed ??= ex;
        }
    }

    private static string? Share(string path, byte[]? root, byte[] folder, byte[] file)
    {
        using (var handle = Open(path, Native.WriteDac | Native.WriteOwner | Native.ReadControl | Native.ReadAttributes))
        {
            if (!Native.GetFileInformationByHandle(handle, out var info))
                throw new IOException($"Не вижу, что это: {path}", Native.LastError());
            var attributes = (FileAttributes)info.Attributes;
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
                return path;
            var isFolder = attributes.HasFlag(FileAttributes.Directory);
            if (!Native.SetKernelObjectSecurity(handle, Owner | Group | Dacl, root ?? (isFolder ? folder : file)))
                throw new IOException($"Права не поставились: {path}", Native.LastError());
            if (!isFolder)
                return null;
        }

        string? link = null;
        foreach (var child in Directory.EnumerateFileSystemEntries(@"\\?\" + path, "*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
            link = Share(child[4..], null, folder, file) ?? link;
        return link;
    }

    private static void Seal(string path, byte[]? descriptor)
    {
        bool folder;
        using (var handle = Open(path, Native.WriteDac | Native.WriteOwner | Native.ReadControl | Native.ReadAttributes))
        {
            folder = IsPlainFolder(handle);
            if (!Native.SetKernelObjectSecurity(handle, Owner | Group | Dacl, descriptor ?? (folder ? Folder : File)))
                throw new IOException($"Права не поставились: {path}", Native.LastError());
        }

        if (!folder)
            return;
        foreach (var child in Directory.EnumerateFileSystemEntries(@"\\?\" + path, "*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
            Seal(child[4..], null);
    }

    internal static SafeFileHandle Open(string path, uint access)
    {
        var handle = Native.CreateFile(@"\\?\" + path, access, Native.ShareAll, IntPtr.Zero, Native.OpenExisting,
            Native.BackupSemantics | Native.OpenReparsePoint, IntPtr.Zero);
        return handle.IsInvalid ? throw new IOException($"Не открывается: {path}", Native.LastError()) : handle;
    }

    internal static bool IsPlainFolder(SafeFileHandle handle)
    {
        if (!Native.GetFileInformationByHandle(handle, out var info))
            throw new IOException("Не вижу, что это за файл", Native.LastError());
        var attributes = (FileAttributes)info.Attributes;
        return attributes.HasFlag(FileAttributes.Directory) && !attributes.HasFlag(FileAttributes.ReparsePoint);
    }

    /// <summary>Владелец SYSTEM: назначить его папке обычная программа не может.</summary>
    /// <param name="handle">С правом ReadControl.</param>
    internal static bool IsOurs(SafeFileHandle handle)
    {
        var bytes = new byte[1024];
        if (!Native.GetKernelObjectSecurity(handle, Owner, bytes, bytes.Length, out _))
            throw new IOException("Не вижу владельца", Native.LastError());
        return new RawSecurityDescriptor(bytes, 0).Owner?.IsWellKnown(WellKnownSidType.LocalSystemSid) == true;
    }

    /// <summary>Номер папки на диске: у копии, даже точной, он другой.</summary>
    internal static string Identity(SafeFileHandle handle) => Native.GetFileInformationByHandle(handle, out var info)
        ? $"{info.VolumeSerial:X8}-{info.IndexHigh:X8}{info.IndexLow:X8}" : throw new IOException("Не вижу, что это за папка", Native.LastError());

    internal static string FinalPath(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(32768);
        if (Native.GetFinalPathNameByHandle(handle, buffer, buffer.Capacity, 0) == 0)
            throw new IOException("Не вижу настоящий путь", Native.LastError());
        var path = buffer.ToString();
        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }

    internal static void Rename(SafeFileHandle folder, string target)
    {
        const int renameInfo = 3, nameAt = 20;
        var name = Encoding.Unicode.GetBytes(@"\\?\" + target);
        var info = new byte[nameAt + name.Length + 2]; // ReplaceIfExists и RootDirectory остаются нулями
        BitConverter.TryWriteBytes(info.AsSpan(16), name.Length);
        name.CopyTo(info, nameAt);
        if (!Native.SetInfo(folder, renameInfo, info, info.Length))
            throw new IOException("Папку держит другая программа", Native.LastError());
    }

    private static byte[] Bytes(string sddl)
    {
        var descriptor = new RawSecurityDescriptor(sddl);
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        return bytes;
    }
}
