using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

/// <summary>
/// Сетевой процесс браузера живёт в AppContainer и ходит только туда, куда браузер выдал ему право. Надеваем такой же
/// токен на поток и смотрим, действуют ли в папке выданные права.
/// </summary>
internal static class Box
{
    private const string Capability = "S-1-15-3-1024-1-2-3-4-5-6-7-8";

    public static void Run(string dir, Action<string, Func<object?>> check)
    {
        var (open, closed) = (Path.Combine(dir, "box"), Path.Combine(dir, "nobox"));
        Directory.CreateDirectory(open);
        Directory.CreateDirectory(closed);
        var folder = new DirectoryInfo(open);
        check("выдать право", () =>
        {
            var rights = folder.GetAccessControl();
            rights.AddAccessRule(new(new SecurityIdentifier(Capability), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            folder.SetAccessControl(rights);
            return folder.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        });
        // До токена: под ним .NET не догрузит свои сборки.
        File.WriteAllText(Path.Combine(open, "warm"), "x");
        File.WriteAllText(Path.Combine(closed, "warm"), File.ReadAllText(Path.Combine(open, "warm")));
        check("файл унаследовал", () => new FileInfo(Path.Combine(open, "warm")).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access));

        using var token = Token();
        check("в песочнице: свой файл", () => Inside(token, () => File.ReadAllText(Path.Combine(open, "warm"))));
        check("в песочнице: создать", () => Inside(token, () => { File.WriteAllText(Path.Combine(open, "new"), "y"); return File.ReadAllText(Path.Combine(open, "new")); }));
        check("в песочнице: чужая папка", () => Inside(token, () => { try { File.ReadAllText(Path.Combine(closed, "warm")); return "открылась?!"; } catch (UnauthorizedAccessException) { return "отказ, как положено"; } }));
        Directory.Delete(open, true);
        Directory.Delete(closed, true);
    }

    private static object? Inside(SafeAccessTokenHandle token, Func<object?> action)
    {
        if (!ImpersonateLoggedOnUser(token))
            throw new Win32Exception();
        try { return action(); }
        finally { RevertToSelf(); }
    }

    private static SafeAccessTokenHandle Token()
    {
        Marshal.ThrowExceptionForHR(DeriveAppContainerSidFromAppContainerName("PawsOff.VmProbe", out var container));
        var sid = new SecurityIdentifier(Capability);
        var bytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bytes, 0);
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        var list = GCHandle.Alloc(new[] { pinned.AddrOfPinnedObject(), 4 }, GCHandleType.Pinned);
        try
        {
            var box = new Capabilities { Container = container, List = list.AddrOfPinnedObject(), Count = 1 };
            using var own = WindowsIdentity.GetCurrent(TokenAccessLevels.AllAccess);
            return CreateAppContainerToken(own.AccessToken, ref box, out var token) ? token : throw new Win32Exception();
        }
        finally
        {
            list.Free();
            pinned.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Capabilities { public IntPtr Container, List; public int Count, Reserved; }

    [DllImport("userenv", CharSet = CharSet.Unicode)]
    private static extern int DeriveAppContainerSidFromAppContainerName(string name, out IntPtr sid);

    [DllImport("kernelbase", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateAppContainerToken(SafeAccessTokenHandle token, ref Capabilities box, out SafeAccessTokenHandle result);

    [DllImport("advapi32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImpersonateLoggedOnUser(SafeAccessTokenHandle token);

    [DllImport("advapi32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RevertToSelf();
}
