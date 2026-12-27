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
        const uint revocationUnknown = 0x800B010E, noRevocationCheck = 0x80092012, revocationOffline = 0x80092013;
        // Спрашиваем только то, что Windows уже знает: в сеть отсюда не ходим, иначе программа ждала бы ответа чужого сервера.
        var result = Verify(file, path, wholeChain: true, out organization);
        // Не знает, это не отказ: иначе без интернета закрылось бы всё.
        return result is revocationUnknown or noRevocationCheck or revocationOffline ? Verify(file, path, wholeChain: false, out organization) : result;
    }

    private static uint Verify(SafeFileHandle file, string path, bool wholeChain, out string? organization)
    {
        organization = null;
        var info = new Native.TrustFile { Size = Marshal.SizeOf<Native.TrustFile>(), Path = path, File = file.DangerousGetHandle() };
        var pointer = Marshal.AllocHGlobal(info.Size);
        Marshal.StructureToPtr(info, pointer, false);
        // Без окон и без сети.
        var data = new Native.TrustData
        {
            Size = Marshal.SizeOf<Native.TrustData>(), Ui = 2, Revocation = wholeChain ? 1 : 0, Choice = 1, Info = pointer, State = 1, Flags = 0x1000,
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

    /// <summary>Издатель из уже проверенной подписи: чужому такое имя сертификата не выдадут.</summary>
    public static bool IsMicrosoft(string? publisher) => publisher is "Microsoft Corporation" || publisher?.StartsWith("Microsoft Windows", StringComparison.Ordinal) == true;

    /// <summary>
    /// Издатель для показа: встроенная подпись или каталог Windows (так подписаны cmd.exe и другие).
    /// null — подписи нет или она недействительна.
    /// </summary>
    public static string? Publisher(string path) => Publisher(path, out _, null);

    /// <param name="Unsigned">
    /// Точно без подписи. Программу из папки Windows, на которую не ответила служба каталогов, такой не считаем:
    /// заморозить cmd.exe или WmiPrvSE.exe значит подвесить полсистемы. Но это поблажка службе, а не программе:
    /// не дала открыть свой файл, значит, без подписи.
    /// </param>
    public readonly record struct Verdict(string? Publisher, bool Unsigned, bool InTime);

    public static Verdict Look(string path, TimeSpan limit)
    {
        // Разглядеть некогда. Установленных не трогаем: морозить всех подряд хуже, чем пропустить одного.
        if (Limited.IsFull)
            return new(null, !IsInstalled(path), false);
        var opened = false;
        var (publisher, known, inTime) = (default(string), false, false);
        try
        {
            inTime = Limited.Run("sign " + path, limit, () => (Publisher(path, out var sure, () => Volatile.Write(ref opened, true)), sure), out var found);
            (publisher, known) = found;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Битый файл: подписи нет.
        }

        return new(publisher, publisher is null && (known || !Volatile.Read(ref opened) || !InWindows(path)), inTime);
    }

    public static bool IsUnsigned(string path) => Look(path, TimeSpan.FromSeconds(10)).Unsigned;

    public static bool InWindows(string path) =>
        path.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>Место, куда без прав администратора программу не положить (кроме папок, чьи права раздали вручную).</summary>
    public static bool IsInstalled(string path) => InWindows(path)
        || Inside(path, Environment.SpecialFolder.ProgramFiles) || Inside(path, Environment.SpecialFolder.ProgramFilesX86);

    private static bool Inside(string path, Environment.SpecialFolder folder) =>
        Environment.GetFolderPath(folder) is { Length: > 0 } root && path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);

    /// <param name="known">Проверить удалось. Не прочитался сам файл, значит, тоже известно: подписи нет.</param>
    internal static string? Publisher(string path, out bool known, Action? opened)
    {
        known = false;
        using var file = Native.CreateFile(path, Native.GenericRead, Native.ShareRead | Native.ShareDelete, IntPtr.Zero, Native.OpenExisting, 0, IntPtr.Zero);
        if (file.IsInvalid)
            return null;
        opened?.Invoke();
        known = true;
        if (Embedded(file, path, out var organization) == 0)
            return organization;
        return Catalog(file, out known) is { } catalog && Open(catalog, out var name) ? name : null;
    }

    /// <summary>Подписан ли файл каталогом Windows, как почти всё в System32.</summary>
    public static bool InCatalog(SafeFileHandle file) => InCatalog(file, out _);

    internal static bool InCatalog(SafeFileHandle file, out bool known) => Catalog(file, out known) is { } catalog && Open(catalog, out _);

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
            // Хеш не посчитался из-за самого файла: его владелец мог запереть содержимое. Поблажка тут ни к чему.
            known = true;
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
