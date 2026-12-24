using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32.SafeHandles;

namespace PawsOff.Protection;

internal static class Signatures
{
    /// <summary>
    /// Код WinVerifyTrust (0 — подпись действительна) и организация из сертификата, которым подписан
    /// именно открытый файл. Только встроенная подпись: по ней решаем, своя ли это программа.
    /// </summary>
    public static uint Embedded(SafeFileHandle file, string path, out string? organization)
    {
        organization = null;
        var info = new Native.TrustFile { Size = Marshal.SizeOf<Native.TrustFile>(), Path = path, File = file.DangerousGetHandle() };
        var pointer = Marshal.AllocHGlobal(info.Size);
        Marshal.StructureToPtr(info, pointer, false);
        // Без окон и без сети. shortcut: отозванный сертификат не заметим, решить до выпуска.
        var data = new Native.TrustData
        {
            Size = Marshal.SizeOf<Native.TrustData>(), Ui = 2, Choice = 1, Info = pointer, State = 1, Flags = 0x1000,
        };
        var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
        try
        {
            var result = Native.WinVerifyTrust(new IntPtr(-1), ref action, ref data);
            if (result == 0)
            {
                var signer = Native.WTHelperGetProvSignerFromChain(Native.WTHelperProvDataFromStateData(data.StateData), 0, false, 0);
                var chain = Native.WTHelperGetProvCertFromChain(signer, 0);
                using var certificate = new X509Certificate2(Marshal.ReadIntPtr(chain, IntPtr.Size));
                organization = Organization(certificate.SubjectName);
            }

            return result;
        }
        finally
        {
            data.State = 2;
            Native.WinVerifyTrust(new IntPtr(-1), ref action, ref data);
            Marshal.DestroyStructure<Native.TrustFile>(pointer);
            Marshal.FreeHGlobal(pointer);
            GC.KeepAlive(file);
        }
    }

    /// <summary>
    /// Издатель для показа: встроенная подпись или каталог Windows (так подписаны cmd.exe и другие).
    /// null — подписи нет или она недействительна.
    /// </summary>
    public static string? Publisher(string path) => Publisher(path, out _);

    /// <summary>
    /// Точно без подписи. Программу из папки Windows, которую проверить не вышло (например, не отвечает служба
    /// каталогов), такой не считаем: заморозить cmd.exe или WmiPrvSE.exe значит подвесить полсистемы.
    /// </summary>
    public static bool IsUnsigned(string path) => Publisher(path, out var known) is null && (known || !InWindows(path));

    public static bool InWindows(string path) =>
        path.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\", StringComparison.OrdinalIgnoreCase);

    /// <param name="known">Проверить удалось.</param>
    public static string? Publisher(string path, out bool known)
    {
        known = false;
        using var file = Native.CreateFile(path, Native.GenericRead, Native.ShareRead | Native.ShareDelete, IntPtr.Zero, Native.OpenExisting, 0, IntPtr.Zero);
        if (file.IsInvalid)
            return null;
        known = true;
        if (Embedded(file, path, out var organization) == 0)
            return organization;
        return Catalog(file, out known) is { } catalog && Open(catalog, out var name) ? name : null;
    }

    /// <summary>Подписан ли файл каталогом Windows, как почти всё в System32.</summary>
    public static bool InCatalog(SafeFileHandle file) => Catalog(file, out _) is { } catalog && Open(catalog, out _);

    private static bool Open(string path, out string? organization)
    {
        organization = null;
        using var file = Native.CreateFile(path, Native.GenericRead, Native.ShareRead, IntPtr.Zero, Native.OpenExisting, 0, IntPtr.Zero);
        return !file.IsInvalid && Embedded(file, path, out organization) == 0;
    }

    // Каталог, в котором записан хеш файла. Положить каталог в системное хранилище может только администратор.
    private static string? Catalog(SafeFileHandle file, out bool known)
    {
        const int notFound = 1168;
        known = false;
        if (!Native.CryptCATAdminAcquireContext2(out var admin, IntPtr.Zero, "SHA256", IntPtr.Zero, 0))
            return null;
        try
        {
            var size = 0;
            Native.CryptCATAdminCalcHashFromFileHandle2(admin, file, ref size, null, 0);
            if (size == 0)
                return null;
            var hash = new byte[size];
            if (!Native.CryptCATAdminCalcHashFromFileHandle2(admin, file, ref size, hash, 0))
                return null;
            var catalog = Native.CryptCATAdminEnumCatalogFromHash(admin, hash, size, 0, IntPtr.Zero);
            known = catalog != IntPtr.Zero || Marshal.GetLastWin32Error() == notFound;
            if (catalog == IntPtr.Zero)
                return null;
            try
            {
                var info = new Native.CatalogInfo { Size = Marshal.SizeOf<Native.CatalogInfo>() };
                return Native.CryptCATCatalogInfoFromContext(catalog, ref info, 0) ? info.Path : null;
            }
            finally
            {
                Native.CryptCATAdminReleaseCatalogContext(admin, catalog, 0);
            }
        }
        finally
        {
            Native.CryptCATAdminReleaseContext(admin, 0);
        }
    }

    private static string? Organization(X500DistinguishedName name) =>
        name.Decode(X500DistinguishedNameFlags.UseNewLines).Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("O=", StringComparison.Ordinal))
            .Select(line => line[2..].Trim('"'))
            .FirstOrDefault();
}
