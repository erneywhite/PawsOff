using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace PawsOff.App;

/// <summary>
/// Действовать с правами обычной программы. Окно запускает служба, и права у него полные: пока мы носим чужие файлы,
/// папку на пути могли бы подменить ссылкой и нашими руками удалить то, до чего вирус сам не дотянется.
/// </summary>
public static class PlainRights
{
    public static void Run(Action act) => Run(() =>
    {
        act();
        return true;
    });

    /// <summary>То же для объектов оболочки Windows: в чужом потоке они работали бы с полными правами.</summary>
    public static void RunShell(Action act)
    {
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failed = null;
        var thread = new Thread(() =>
        {
            try
            {
                Run(act);
            }
            catch (Exception ex)
            {
                failed = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
            }
        }) { IsBackground = true, Name = "PlainShell" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failed?.Throw();
    }

    /// <exception cref="Win32Exception">Урезать права не вышло. С полными не работаем.</exception>
    public static T Run<T>(Func<T> act)
    {
        using var own = WindowsIdentity.GetCurrent(TokenAccessLevels.AllAccess);
        if (!new WindowsPrincipal(own).IsInRole(WindowsBuiltInRole.Administrator))
            return act();
        if (!CreateRestrictedToken(own.AccessToken, LuaToken, 0, IntPtr.Zero, 0, IntPtr.Zero, 0, IntPtr.Zero, out var plain))
            throw new Win32Exception();
        using (plain)
        {
            var medium = new SecurityIdentifier("S-1-16-8192");
            var sid = new byte[medium.BinaryLength];
            medium.GetBinaryForm(sid, 0);
            var pin = GCHandle.Alloc(sid, GCHandleType.Pinned);
            try
            {
                var label = new Label { Sid = pin.AddrOfPinnedObject(), Attributes = 0x20 };
                if (!SetTokenInformation(plain, 25, ref label, Marshal.SizeOf<Label>()))
                    throw new Win32Exception();
            }
            finally
            {
                pin.Free();
            }

            if (!DuplicateTokenEx(plain, (uint)TokenAccessLevels.AllAccess, IntPtr.Zero, 2, 2, out var acting))
                throw new Win32Exception();
            using (acting)
                return WindowsIdentity.RunImpersonated(acting, act);
        }
    }

    // Те же ограничения, что Windows накладывает на обычные программы администратора.
    private const uint LuaToken = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct Label
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [DllImport("advapi32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateRestrictedToken(SafeAccessTokenHandle token, uint flags, int disabled, IntPtr disable, int deleted, IntPtr delete, int restricted, IntPtr restrict, out SafeAccessTokenHandle made);

    [DllImport("advapi32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetTokenInformation(SafeAccessTokenHandle token, int kind, ref Label label, int size);

    [DllImport("advapi32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(SafeAccessTokenHandle token, uint access, IntPtr security, int level, int kind, out SafeAccessTokenHandle made);
}
