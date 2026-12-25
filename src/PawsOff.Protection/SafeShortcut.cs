using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace PawsOff.Protection;

/// <summary>
/// Ярлык «Сейф» в профиле: его человек видит вместо папки. Подменить его значит показать своё окно с вопросом о PIN,
/// поэтому файл принадлежит системе, а страж держит его открытым: ни удалить, ни переименовать.
/// </summary>
internal static class SafeShortcut
{
    private const uint ReadData = 1, WriteData = 2;

    public static string PathFor(string view) => view + ".lnk";

    /// <summary>Папку выше должен держать вызывающий.</summary>
    /// <param name="owner">Чей файл считаем своим. Не система бывает только в тестах.</param>
    /// <returns>Описатель, пока он открыт, ярлык на месте.</returns>
    public static SafeFileHandle Place(string path, byte[] data, string userSid, Action<string> log, string owner = "SY")
    {
        if (Native.GetFileAttributes(path) != Native.InvalidAttributes)
        {
            if (IsOurs(path, owner))
            {
                if (Hold(path) is { IsInvalid: false } known)
                {
                    if (Holds(known, data))
                        return known;
                    known.Dispose();
                }

                Remove(path, owner);
            }
            else
            {
                // Чужое не удаляем, отодвигаем.
                var aside = $"{path}.foreign-{DateTime.Now:yyyyMMdd-HHmmss}";
                Directory.Move(path, aside);
                log($"сейф: на месте ярлыка было чужое, отложено: {aside}");
            }
        }

        Write(path, data, $"O:{owner}D:P(A;;FA;;;SY)(A;;0x1200a9;;;{userSid})");
        var link = Hold(path);
        if (link.IsInvalid)
            throw new IOException($"Ярлык не удержан: {path}", Native.LastError());
        // Между записью и этим местом файл никто не держал.
        if (IsOurs(path, owner) && Holds(link, data))
            return link;
        link.Dispose();
        throw new IOException($"Ярлык подменили: {path}");
    }

    public static bool Remove(string path, string owner = "SY")
    {
        using var file = Open(path, Native.Delete | Native.ReadAttributes | Native.ReadControl, Native.ShareAll);
        return !file.IsInvalid && OwnerOf(file) == new SecurityIdentifier(owner) && GuardedVolume.SetDisposition(file, true);
    }

    private static bool IsOurs(string path, string owner)
    {
        using var file = Open(path, Native.ReadAttributes | Native.ReadControl, Native.ShareAll);
        return !file.IsInvalid && OwnerOf(file) == new SecurityIdentifier(owner);
    }

    private static SecurityIdentifier? OwnerOf(SafeFileHandle file)
    {
        var bytes = new byte[1024];
        return Native.GetKernelObjectSecurity(file, 1, bytes, bytes.Length, out _) ? new RawSecurityDescriptor(bytes, 0).Owner : null;
    }

    private static bool Holds(SafeFileHandle file, byte[] data)
    {
        if (RandomAccess.GetLength(file) != data.Length)
            return false;
        var found = new byte[data.Length];
        return RandomAccess.Read(file, found, 0) == data.Length && found.AsSpan().SequenceEqual(data);
    }

    private static SafeFileHandle Hold(string path) => Open(path, ReadData | Native.ReadAttributes | Native.ReadControl | Native.Synchronize, Native.ShareRead);

    private static SafeFileHandle Open(string path, uint access, uint share) =>
        Native.CreateFile(path, access, share, IntPtr.Zero, Native.OpenExisting, Native.BackupSemantics | Native.OpenReparsePoint, IntPtr.Zero);

    // Права даём сразу при создании, а CreateNew с OpenReparsePoint не пойдёт по ссылке, которую успели подложить.
    private static void Write(string path, byte[] data, string sddl)
    {
        var security = new RawSecurityDescriptor(sddl);
        var bytes = new byte[security.BinaryLength];
        security.GetBinaryForm(bytes, 0);
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        var size = Marshal.SizeOf<SecurityAttributes>();
        var attributes = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(new SecurityAttributes { Length = size, Descriptor = pinned.AddrOfPinnedObject() }, attributes, false);
            using var file = Native.CreateFile(path, WriteData | Native.Synchronize, 0, attributes, Native.CreateNew, Native.OpenReparsePoint, IntPtr.Zero);
            if (file.IsInvalid)
                throw new IOException($"Ярлык не создался: {path}", Native.LastError());
            RandomAccess.Write(file, data, 0);
        }
        finally
        {
            Marshal.FreeHGlobal(attributes);
            pinned.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr Descriptor;
        public int Inherit;
    }
}
