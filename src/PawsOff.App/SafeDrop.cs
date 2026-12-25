using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using PawsOff.Core;

namespace PawsOff.App;

/// <summary>
/// Приём файлов из меню Проводника (<see cref="SafeMenu"/>). Проводник создаёт объект по номеру класса и «бросает» на него
/// всё выделенное. Окно службы работает с полными правами, и Проводник его объектов не видит, поэтому принимает отдельная
/// копия программы: передаст список окну и закроется.
/// </summary>
public static class SafeDrop
{
    /// <summary>Звать из потока окна: туда же придут и файлы.</summary>
    /// <returns>false: принять не сможем.</returns>
    public static bool Listen(Action<IReadOnlyList<string>> dropped)
    {
        var id = new Guid(SafeMenu.Id);
        return CoRegisterClassObject(ref id, new Factory(dropped), 4, 1, out _) >= 0;
    }

    [ComImport, Guid("00000001-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IClassFactory
    {
        [PreserveSig]
        int CreateInstance(IntPtr outer, ref Guid wanted, out IntPtr made);
        [PreserveSig]
        int LockServer([MarshalAs(UnmanagedType.Bool)] bool on);
    }

    [ComImport, Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDropTarget
    {
        [PreserveSig]
        int DragEnter(IDataObject data, int keys, long point, ref int effect);
        [PreserveSig]
        int DragOver(int keys, long point, ref int effect);
        [PreserveSig]
        int DragLeave();
        [PreserveSig]
        int Drop(IDataObject data, int keys, long point, ref int effect);
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class Factory(Action<IReadOnlyList<string>> dropped) : IClassFactory
    {
        public int CreateInstance(IntPtr outer, ref Guid wanted, out IntPtr made)
        {
            made = IntPtr.Zero;
            if (outer != IntPtr.Zero)
                return unchecked((int)0x80040110);
            var target = Marshal.GetIUnknownForObject(new Target(dropped));
            try
            {
                return Marshal.QueryInterface(target, in wanted, out made);
            }
            finally
            {
                Marshal.Release(target);
            }
        }

        public int LockServer(bool on) => 0;
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class Target(Action<IReadOnlyList<string>> dropped) : IDropTarget
    {
        // Копируем и удаляем мы сами, Проводнику трогать исходники нечего.
        private const int Copy = 1;

        public int DragEnter(IDataObject data, int keys, long point, ref int effect) => DragOver(keys, point, ref effect);

        public int DragOver(int keys, long point, ref int effect)
        {
            effect &= Copy;
            return 0;
        }

        public int DragLeave() => 0;

        public int Drop(IDataObject data, int keys, long point, ref int effect)
        {
            effect &= Copy;
            try
            {
                if (Files(data) is { Count: > 0 } files)
                    dropped(files);
                return 0;
            }
            catch (Exception ex)
            {
                return ex.HResult;
            }
        }
    }

    private static List<string> Files(IDataObject data)
    {
        var format = new FORMATETC { cfFormat = 15, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = TYMED.TYMED_HGLOBAL };
        data.GetData(ref format, out var medium);
        try
        {
            var files = new List<string>();
            var count = DragQueryFileW(medium.unionmember, uint.MaxValue, null, 0);
            for (uint i = 0; i < count; i++)
            {
                var path = new StringBuilder((int)DragQueryFileW(medium.unionmember, i, null, 0) + 1);
                if (DragQueryFileW(medium.unionmember, i, path, (uint)path.Capacity) > 0)
                    files.Add(path.ToString());
            }

            return files;
        }
        finally
        {
            ReleaseStgMedium(ref medium);
        }
    }

    [DllImport("ole32")]
    private static extern int CoRegisterClassObject(ref Guid id, [MarshalAs(UnmanagedType.IUnknown)] object factory, uint context, uint flags, out uint cookie);

    [DllImport("ole32")]
    private static extern void ReleaseStgMedium(ref STGMEDIUM medium);

    [DllImport("shell32", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFileW(IntPtr drop, uint index, StringBuilder? path, uint size);
}
