using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using Microsoft.Win32;

namespace PawsOff.App;

/// <summary>
/// Windows запоминает, что человек открывал: «Недавние», быстрый доступ, списки у значков на панели задач. Сейф закрыт, а
/// имена его файлов лежат на диске C открыто. Убираем только записи о файлах сейфа. Содержимого там нет.
/// shortcut: имена папок сейфа остаются в настройках вида Проводника (BagMRU), а имена файлов в свободном месте внутри
/// списков; переделать, если найдётся способ убрать их, не сбивая человеку остальные настройки.
/// </summary>
public sealed class SafeTraces(IReadOnlyList<string> roots, IReadOnlyList<string>? exact = null)
{
    private const string Explorer = @"Software\Microsoft\Windows\CurrentVersion\Explorer";
    private const string QuickAccess = "shell:::{679f85cb-0220-4080-b29b-5540cc05aab6}";
    private static readonly Lock Busy = new();
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>В своём потоке: оболочке нужен STA, а перебор программ занимает до секунды.</summary>
    /// <param name="moved">Файлы, которые унесли в сейф: об их прежних местах Windows тоже помнит.</param>
    public static void CleanInBackground(string view, IReadOnlyList<string>? moved = null)
    {
        var mount = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PawsOffMnt", "safe");
        var thread = new Thread(() =>
        {
            lock (Busy)
                new SafeTraces([view, mount, .. moved ?? []], moved).Clean();
        }) { IsBackground = true, Name = "SafeTraces" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private void Clean()
    {
        // Каждое место само по себе: сломалось одно, остальные всё равно убираем.
        // Реестр последним: пути там нет, и чужое от своего отличаем по именам, найденным раньше.
        Quietly(CleanQuickAccess);
        Quietly(CleanJumpLists);
        Quietly(CleanShortcuts);
        Quietly(CleanDialogs);
        Quietly(CleanRecentNames);
    }

    /// <summary>Сам сейф не прячем, только то, что внутри.</summary>
    public static bool IsInside(string? path, IReadOnlyList<string> roots) =>
        path is not null && roots.Any(r => path.StartsWith(r.TrimEnd('\\') + '\\', StringComparison.OrdinalIgnoreCase));

    /// <summary>Порядок записей в реестре: номера по четыре байта, в конце −1.</summary>
    public static byte[] Without(byte[] order, IReadOnlySet<int> gone)
    {
        var kept = new List<byte>();
        for (var i = 0; i + 4 <= order.Length; i += 4)
        {
            if (!gone.Contains(BitConverter.ToInt32(order, i)))
                kept.AddRange(order.AsSpan(i, 4));
        }

        return [.. kept];
    }

    private bool Ours(string? path)
    {
        if (!IsInside(path, roots) && exact?.Contains(path, StringComparer.OrdinalIgnoreCase) != true)
            return false;
        _names.Add(Path.GetFileName(path!.TrimEnd('\\')));
        return true;
    }

    private void CleanQuickAccess()
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", throwOnError: true)!)!;
        var items = shell.NameSpace(QuickAccess).Items();
        for (var i = (int)items.Count - 1; i >= 0; i--)
        {
            var item = items.Item(i);
            // Закреплённое человеком команда не трогает.
            if (Ours((string)item.Path))
                item.InvokeVerb("remove");
        }
    }

    private void CleanJumpLists()
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", throwOnError: true)!)!;
        var apps = new List<string> { "Microsoft.Windows.Explorer" };
        var items = shell.NameSpace("shell:AppsFolder").Items();
        for (var i = 0; i < (int)items.Count; i++)
            apps.Add((string)items.Item(i).Path);
        foreach (var app in apps)
            Quietly(() => CleanJumpList(app));
    }

    private void CleanJumpList(string app)
    {
        foreach (var kind in (int[])[0, 1])
        {
            var lists = (IApplicationDocumentLists)Create("86bec222-30f2-47e0-9f25-60d11cd75c28");
            lists.SetAppID(app);
            var wanted = typeof(IObjectArray).GUID;
            if (lists.GetList(kind, 0, ref wanted, out var list) < 0 || list is null)
                continue;
            list.GetCount(out var count);
            for (uint i = 0; i < count; i++)
            {
                var unknown = new Guid("00000000-0000-0000-C000-000000000046");
                if (list.GetAt(i, ref unknown, out var entry) < 0 || entry is not IShellItem item || item.GetDisplayName(0x80058000, out var path) < 0 || !Ours(path))
                    continue;
                var destinations = (IApplicationDestinations)Create("86c14003-4d6b-4ef3-a7b4-0506663b2e68");
                destinations.SetAppID(app);
                destinations.RemoveDestination(entry);
            }
        }
    }

    private void CleanShortcuts()
    {
        foreach (var file in Directory.EnumerateFiles(Environment.GetFolderPath(Environment.SpecialFolder.Recent), "*.lnk"))
        {
            Quietly(() =>
            {
                var link = (IShellLinkW)Create("00021401-0000-0000-C000-000000000046");
                ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Load(file, 0);
                var path = new StringBuilder(1024);
                if (link.GetPath(path, path.Capacity, IntPtr.Zero, 4) >= 0 && Ours(path.ToString()))
                    PlainRights.Run(() => File.Delete(file)); // «Недавние» могли подменить ссылкой в чужую папку
            });
        }
    }

    // Окна «Открыть» и «Сохранить как»: последние файлы и последняя папка каждой программы.
    private void CleanDialogs()
    {
        using (var files = Registry.CurrentUser.OpenSubKey(Explorer + @"\ComDlg32\OpenSavePidlMRU"))
        {
            foreach (var kind in files?.GetSubKeyNames() ?? [])
                Remove(@"ComDlg32\OpenSavePidlMRU\" + kind, data => Ours(PathOf(data, 0)));
        }

        // Перед папкой записано имя программы.
        Remove(@"ComDlg32\LastVisitedPidlMRU", data => Ours(PathOf(data, NameOf(data).Length * 2 + 2)));
    }

    private void CleanRecentNames()
    {
        if (_names.Count == 0)
            return;
        Remove("RecentDocs", data => _names.Contains(NameOf(data)));
        using var kinds = Registry.CurrentUser.OpenSubKey(Explorer + @"\RecentDocs");
        foreach (var kind in kinds?.GetSubKeyNames() ?? [])
            Remove(@"RecentDocs\" + kind, data => _names.Contains(NameOf(data)));
    }

    private static void Remove(string place, Func<byte[], bool> ours)
    {
        using var key = Registry.CurrentUser.OpenSubKey(Explorer + '\\' + place, writable: true);
        if (key?.GetValue("MRUListEx") is not byte[] order)
            return;
        var gone = key.GetValueNames().Where(n => int.TryParse(n, out _) && key.GetValue(n) is byte[] data && ours(data)).Select(int.Parse).ToHashSet();
        if (gone.Count == 0)
            return;
        key.SetValue("MRUListEx", Without(order, gone), RegistryValueKind.Binary);
        foreach (var number in gone)
            key.DeleteValue(number.ToString(), throwOnMissingValue: false);
    }

    /// <summary>Имя в начале записи, до нулевого символа.</summary>
    public static string NameOf(byte[] data)
    {
        var text = Encoding.Unicode.GetString(data, 0, data.Length & ~1);
        var end = text.IndexOf('\0');
        return end < 0 ? text : text[..end];
    }

    /// <summary>
    /// Список звеньев пути: у каждого впереди длина, в конце ноль. Реестр пишет кто угодно, поэтому сначала проверяем, что
    /// список не выходит за край.
    /// </summary>
    public static bool IsWholeList(byte[] data, int from)
    {
        while (from >= 0 && from + 2 <= data.Length)
        {
            int size = BitConverter.ToUInt16(data, from);
            if (size == 0)
                return true;
            if (size < 2)
                return false;
            from += size;
        }

        return false;
    }

    private static string? PathOf(byte[] data, int from)
    {
        if (!IsWholeList(data, from))
            return null;
        var path = new StringBuilder(1024);
        return SHGetPathFromIDListEx(data[from..], path, path.Capacity, 0) ? path.ToString() : null;
    }

    private static object Create(string id) => Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid(id), throwOnError: true)!)!;

    private static void Quietly(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or IOException or UnauthorizedAccessException or SecurityException
            or ArgumentException or Win32Exception or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or NotImplementedException)
        {
            // Уборка по возможности: сейф закрыт и без неё.
        }
    }

    [DllImport("shell32", CharSet = CharSet.Unicode)]
    private static extern bool SHGetPathFromIDListEx(byte[] list, StringBuilder path, int size, int options);

    [ComImport, Guid("12337d35-94c6-48a0-bce7-6a9c69d4d600"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationDestinations
    {
        void SetAppID([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig]
        int RemoveDestination([MarshalAs(UnmanagedType.IUnknown)] object item);
    }

    [ComImport, Guid("3c594f9f-9f30-47a1-979a-c9e83d3d0a06"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationDocumentLists
    {
        void SetAppID([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig]
        int GetList(int kind, uint count, ref Guid wanted, [MarshalAs(UnmanagedType.Interface)] out IObjectArray? list);
    }

    [ComImport, Guid("92CA9DCD-5622-4bba-A805-5E9F541BD8C9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IObjectArray
    {
        void GetCount(out uint count);
        [PreserveSig]
        int GetAt(uint index, ref Guid wanted, [MarshalAs(UnmanagedType.IUnknown)] out object? item);
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler();
        void GetParent();
        [PreserveSig]
        int GetDisplayName(uint form, [MarshalAs(UnmanagedType.LPWStr)] out string? name);
    }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        [PreserveSig]
        int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int size, IntPtr data, uint flags);
    }
}
