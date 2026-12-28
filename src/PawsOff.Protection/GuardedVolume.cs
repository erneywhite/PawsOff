using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Fsp;
using Microsoft.Win32.SafeHandles;
using FspFileInfo = Fsp.Interop.FileInfo;
using FspVolumeInfo = Fsp.Interop.VolumeInfo;

namespace PawsOff.Protection;

/// <summary>
/// Том WinFsp поверх папки, доступной только SYSTEM. Перед каждым открытием спрашивает, кого пускать:
/// номер процесса известен раньше, чем ему уйдёт первый байт.
/// </summary>
/// <param name="userSid">Чья это папка; null, если общая: Steam один на всех пользователей компьютера.</param>
/// <param name="allow">Номер процесса, путь внутри тома и какой доступ просят (0, если только узнать о файле). Любой сбой внутри означает отказ.</param>
/// <param name="badge">Наш desktop.ini со значком папки; null, если значок показывать не надо.</param>
internal sealed class GuardedVolume(string root, string? userSid, Func<int, string, uint, bool> allow, Func<string?>? badge = null,
    Func<string, bool>? secret = null) : FileSystemBase
{
    /// <summary>В правах, которые спрашивают у allow: создают новый файл или папку. Настоящие права этот бит не занимают.</summary>
    public const uint Creating = 0x10000000;

    private const uint DirectoryFile = 0x1; // FILE_DIRECTORY_FILE
    private const uint WriteData = 0x2, AppendData = 0x4;
    private const ulong AllocationUnit = 4096;

    private readonly VaultRoot _root = new(root);

    // Видимые права как у обычной папки пользователя: решает не ACL, а проверка программы.
    private readonly VisibleRights _rights = new(Descriptor(
        $"O:{userSid ?? "BA"}G:{userSid ?? "BA"}D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FA;;;{userSid ?? "BU"})"));

    private readonly byte[] _readOnly = Descriptor("O:SYG:SYD:P(A;;FA;;;SY)(A;;FR;;;WD)");

    // Этот файл читают все, Проводник тоже: в нём только путь к значку. Среди данных программы его нет.
    private string? Badge(string name) =>
        name.Equals(@"\desktop.ini", StringComparison.OrdinalIgnoreCase) ? badge?.Invoke() : null;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<Opened, byte> _open = new();

    /// <summary>
    /// Закрыть всё, что осталось открытым. Звать, когда том уже снят: отображённые в память файлы Windows держит дольше
    /// самой программы, и о них нас уже не спросят. С открытым файлом внутри папку на место не перенести.
    /// </summary>
    /// <returns>Сколько таких нашлось.</returns>
    public int CloseLeft()
    {
        var left = _open.Keys.ToArray();
        foreach (var opened in left)
            opened.Handle.Dispose();
        _open.Clear();
        return left.Length;
    }

    private sealed class Opened(SafeFileHandle handle, bool directory)
    {
        public readonly SafeFileHandle Handle = handle;
        public readonly bool Directory = directory;
        public List<Entry>? Entries;
    }

    private readonly record struct Entry(string Name, FspFileInfo Info);

    private static byte[] Descriptor(string sddl)
    {
        var descriptor = new RawSecurityDescriptor(sddl);
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        return bytes;
    }

    public override int ExceptionHandler(Exception ex) =>
        (ex.HResult & 0xFFFF0000) == 0x80070000 ? Status((uint)ex.HResult & 0xFFFF) : STATUS_UNEXPECTED_IO_ERROR;

    public override int Init(object host0)
    {
        var host = (FileSystemHost)host0;
        host.SectorSize = (ushort)AllocationUnit;
        host.SectorsPerAllocationUnit = 1;
        host.MaxComponentLength = 255;
        host.FileInfoTimeout = 1000;
        host.CaseSensitiveSearch = false;
        host.CasePreservedNames = true;
        host.UnicodeOnDisk = true;
        host.PersistentAcls = true;
        host.PostCleanupWhenModifiedOnly = true;
        host.PassQueryDirectoryPattern = true;
        host.FlushAndPurgeOnCleanup = true;
        host.VolumeCreationTime = (ulong)Directory.GetCreationTimeUtc(root).ToFileTimeUtc();
        return STATUS_SUCCESS;
    }

    public override int GetVolumeInfo(out FspVolumeInfo info)
    {
        info = default;
        var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!);
        info.TotalSize = (ulong)drive.TotalSize;
        info.FreeSize = (ulong)drive.AvailableFreeSpace;
        return STATUS_SUCCESS;
    }

    public override int GetSecurityByName(string name, out uint attributes, ref byte[] security)
    {
        var ini = Badge(name);
        if (ini is not null)
        {
            attributes = Native.GetFileAttributes(ini);
            if (attributes == Native.InvalidAttributes)
                return LastStatus();
        }
        else
        {
            attributes = 0;
            using var handle = _root.Open(name, Native.ReadAttributes);
            if (handle.IsInvalid || !Native.GetFileInformationByHandle(handle, out var found))
            {
                // Ответ «такого нет» тоже подсказка: перебором имён чужой узнал бы, что здесь лежит.
                var status = LastStatus();
                return Allowed(name) ? status : STATUS_ACCESS_DENIED;
            }

            attributes = found.Attributes;
        }

        if (security is not null)
            security = ini is null ? _rights.Of(name, (attributes & (uint)FileAttributes.Directory) != 0) : _readOnly;
        return STATUS_SUCCESS;
    }

    public override int GetSecurity(object node, object desc, ref byte[] security)
    {
        var opened = (Opened)desc;
        security = _root.Inside(opened.Handle) is { } path ? _rights.Of(path, opened.Directory) : _readOnly;
        return STATUS_SUCCESS;
    }

    // Права на настоящих файлах не меняем: они должны оставаться доступны только SYSTEM.
    public override int SetSecurity(object node, object desc, AccessControlSections sections, byte[] security)
    {
        var opened = (Opened)desc;
        if (_root.Inside(opened.Handle) is not { } path)
            return STATUS_ACCESS_DENIED;
        byte[] changed = null!;
        var status = ModifySecurityDescriptorEx(_rights.Of(path, opened.Directory), sections, security, ref changed);
        if (status != STATUS_SUCCESS)
            return status;
        return _rights.Set(path, changed) ? STATUS_SUCCESS : STATUS_INSUFFICIENT_RESOURCES;
    }

    public override int Create(string name, uint options, uint access, uint attributes, byte[] security, ulong allocation,
        out object node, out object desc, out FspFileInfo info, out string normalized)
    {
        node = desc = null!;
        normalized = null!;
        info = default;
        if (Badge(name) is not null || !Allowed(name, access & ~Creating | Creating))
            return STATUS_ACCESS_DENIED;

        var directory = (options & DirectoryFile) != 0;
        var flags = 0u;
        attributes &= 0x7FFFF & ~(uint)FileAttributes.Directory;
        if (directory)
        {
            // Только так CreateFile создаёт папку сразу с открытым описателем.
            flags |= Native.PosixSemantics;
            attributes |= (uint)FileAttributes.Directory;
        }
        else
        {
            attributes |= (uint)FileAttributes.Archive;
        }

        // Права не передаём: файл наследует доступ только для SYSTEM, иначе его открыли бы по прямому пути.
        return Finish(_root.Create(name, access | Native.WriteAttributes, flags | attributes), directory, out desc, out info);
    }

    public override int Open(string name, uint options, uint access,
        out object node, out object desc, out FspFileInfo info, out string normalized)
    {
        node = desc = null!;
        normalized = null!;
        info = default;
        if (Badge(name) is { } ini)
        {
            if ((access & ~Native.ReadOnlyAccess) != 0)
                return STATUS_ACCESS_DENIED;
            return Finish(Native.CreateFile(ini, Native.GenericRead, Native.ShareRead, IntPtr.Zero, Native.OpenExisting, 0, IntPtr.Zero),
                false, out desc, out info);
        }

        if (!Allowed(name, access))
            return STATUS_ACCESS_DENIED;

        // Перезапись существующего файла меняет и атрибуты.
        if ((access & (WriteData | AppendData)) != 0)
            access |= Native.WriteAttributes;
        var handle = _root.Open(name, access);
        // У файла бывает второе имя, короткое: «STATE~1.VSC». Смотрим, что открылось на самом деле.
        if (!handle.IsInvalid && IsHidden(name, _root.Inside(handle), access))
        {
            handle.Dispose();
            return STATUS_ACCESS_DENIED;
        }

        return Finish(handle, null, out desc, out info);
    }

    /// <summary>Под открытым именем нашёлся закрытый файл, и этому процессу его нельзя.</summary>
    private bool IsHidden(string name, string? real, uint access) => secret is not null && !secret(name) && (real is null || secret(real) && !Allowed(real, access));

    private int Finish(SafeFileHandle handle, bool? directory, out object desc, out FspFileInfo info)
    {
        desc = null!;
        info = default;
        if (handle.IsInvalid)
        {
            var status = LastStatus();
            handle.Dispose();
            return status;
        }

        var result = Query(handle, out info);
        // По ссылке служба с правами SYSTEM вышла бы из охраняемой папки.
        if (result == STATUS_SUCCESS && (info.FileAttributes & (uint)FileAttributes.ReparsePoint) != 0)
            result = STATUS_ACCESS_DENIED;
        if (result != STATUS_SUCCESS)
        {
            handle.Dispose();
            return result;
        }

        var opened = new Opened(handle, directory ?? (info.FileAttributes & (uint)FileAttributes.Directory) != 0);
        _open[opened] = 0;
        desc = opened;
        return STATUS_SUCCESS;
    }

    private bool Allowed(string name, uint access = 0)
    {
        if (secret is not null && !secret(name))
            return true;
        try
        {
            return allow(GetOperationProcessId(), name, access);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public override int Overwrite(object node, object desc, uint attributes, bool replace, ulong allocation, out FspFileInfo info)
    {
        var handle = ((Opened)desc).Handle;
        info = default;
        if (Query(handle, out var current) is var status and not STATUS_SUCCESS)
            return status;
        var basic = new Native.BasicInfo
        {
            Attributes = (replace ? attributes : attributes | current.FileAttributes) | (uint)FileAttributes.Archive,
        };
        if (!Native.SetBasicInfo(handle, 0, ref basic, Marshal.SizeOf<Native.BasicInfo>()))
            return LastStatus();
        return Resize(handle, 0) is var resized and not STATUS_SUCCESS ? resized : Query(handle, out info);
    }

    public override void Cleanup(object node, object desc, string name, uint flags)
    {
        if ((flags & CleanupDelete) == 0)
            return;
        var handle = ((Opened)desc).Handle;
        if (SetDisposition(handle, true))
            _rights.Remove(name);
        handle.Dispose();
    }

    public override void Close(object node, object desc)
    {
        _open.TryRemove((Opened)desc, out _);
        ((Opened)desc).Handle.Dispose();
    }

    public override unsafe int Read(object node, object desc, IntPtr buffer, ulong offset, uint length, out uint done)
    {
        done = (uint)RandomAccess.Read(((Opened)desc).Handle, new Span<byte>((void*)buffer, (int)length), (long)offset);
        return done == 0 && length != 0 ? STATUS_END_OF_FILE : STATUS_SUCCESS;
    }

    public override unsafe int Write(object node, object desc, IntPtr buffer, ulong offset, uint length,
        bool toEnd, bool constrained, out uint done, out FspFileInfo info)
    {
        var handle = ((Opened)desc).Handle;
        done = 0;
        if (Query(handle, out info) is var status and not STATUS_SUCCESS)
            return status;
        var size = info.FileSize;
        if (constrained)
        {
            // Запись из кэша не должна удлинять файл.
            if (offset >= size)
                return STATUS_SUCCESS;
            length = (uint)Math.Min(length, size - offset);
        }

        RandomAccess.Write(handle, new ReadOnlySpan<byte>((void*)buffer, (int)length), (long)(toEnd ? size : offset));
        done = length;
        return Query(handle, out info);
    }

    public override int Flush(object node, object desc, out FspFileInfo info)
    {
        info = default;
        if (desc is not Opened opened)
            return STATUS_SUCCESS; // просьба сбросить весь том: свои буферы мы не держим
        RandomAccess.FlushToDisk(opened.Handle);
        return Query(opened.Handle, out info);
    }

    public override int GetFileInfo(object node, object desc, out FspFileInfo info) => Query(((Opened)desc).Handle, out info);

    public override int SetBasicInfo(object node, object desc, uint attributes, ulong created, ulong accessed, ulong written, ulong changed, out FspFileInfo info)
    {
        var handle = ((Opened)desc).Handle;
        info = default;
        var basic = new Native.BasicInfo
        {
            // У Windows 0 значит «не менять», у WinFsp это 0xFFFFFFFF, а 0 — «снять все».
            Attributes = attributes switch
            {
                Native.InvalidAttributes => 0,
                0 => (uint)FileAttributes.Normal,
                _ => attributes,
            },
            Created = created, Accessed = accessed, Written = written, Changed = changed,
        };
        return Native.SetBasicInfo(handle, 0, ref basic, Marshal.SizeOf<Native.BasicInfo>()) ? Query(handle, out info) : LastStatus();
    }

    public override int SetFileSize(object node, object desc, ulong size, bool allocation, out FspFileInfo info)
    {
        var handle = ((Opened)desc).Handle;
        if (Query(handle, out info) is var status and not STATUS_SUCCESS)
            return status;
        // Место заранее не резервируем, но меньший размер обязан обрезать файл.
        if (allocation && info.FileSize <= size)
            return STATUS_SUCCESS;
        return Resize(handle, size) is var resized and not STATUS_SUCCESS ? resized : Query(handle, out info);
    }

    public override int SetDelete(object node, object desc, string name, bool delete) =>
        SetDisposition(((Opened)desc).Handle, delete) ? STATUS_SUCCESS : LastStatus();

    public override int Rename(object node, object desc, string from, string to, bool replace)
    {
        if (Badge(from) is not null || Badge(to) is not null)
            return STATUS_ACCESS_DENIED;
        // Прежнее имя проверили, когда файл открывали. Новым можно было бы затереть закрытый файл или подложить свой.
        if (secret is not null)
        {
            if (!Allowed(to, WriteData | Creating))
                return STATUS_ACCESS_DENIED;
            using var old = _root.Open(to, Native.ReadAttributes);
            if (!old.IsInvalid && IsHidden(to, _root.Inside(old), WriteData))
                return STATUS_ACCESS_DENIED;
        }

        if (!_root.Move(from, to, replace))
            return LastStatus();
        _rights.Move(from, to);
        return STATUS_SUCCESS;
    }

    public override bool ReadDirectoryEntry(object node, object desc, string pattern, string marker,
        ref object context, out string name, out FspFileInfo info)
    {
        var opened = (Opened)desc;
        if (context is not int index)
        {
            if (opened.Entries is null || marker is null)
                opened.Entries = List(opened, pattern);
            index = marker is null ? 0 : opened.Entries.FindIndex(e => string.CompareOrdinal(e.Name, marker) > 0);
            if (index < 0)
                index = opened.Entries.Count;
        }

        if (index >= opened.Entries!.Count)
        {
            name = null!;
            info = default;
            return false;
        }

        (name, info) = opened.Entries[index];
        context = index + 1;
        return true;
    }

    private List<Entry> List(Opened directory, string? pattern)
    {
        var entries = new List<Entry>();
        if (_root.Locate(directory.Handle) is not { } path)
            return entries;
        if (!_root.IsRoot(path))
        {
            Query(directory.Handle, out var self);
            entries.Add(new Entry(".", self));
            entries.Add(new Entry("..", self));
        }

        // Возвращать «.» и «..» при точном имени не страшно: драйвер сам отсеет лишнее по шаблону.
        if (pattern is not null && pattern.IndexOfAny(['*', '?', '<', '>', '"']) < 0)
        {
            FileSystemInfo single = new FileInfo(Path.Join(path, pattern));
            if (single.Exists || (single = new DirectoryInfo(single.FullName)).Exists)
                Add(single);
        }
        else
        {
            var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, MatchType = MatchType.Simple };
            foreach (var item in new DirectoryInfo(path).EnumerateFileSystemInfos("*", options))
            {
                if (pattern is null || FileSystemName.MatchesWin32Expression(pattern, item.Name))
                    Add(item);
            }
        }

        entries.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        return entries;

        void Add(FileSystemInfo item)
        {
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                return;
            var size = item is FileInfo file ? (ulong)file.Length : 0;
            entries.Add(new Entry(item.Name, new FspFileInfo
            {
                FileAttributes = (uint)item.Attributes,
                FileSize = size,
                AllocationSize = RoundUp(size),
                CreationTime = (ulong)item.CreationTimeUtc.ToFileTimeUtc(),
                LastAccessTime = (ulong)item.LastAccessTimeUtc.ToFileTimeUtc(),
                LastWriteTime = (ulong)item.LastWriteTimeUtc.ToFileTimeUtc(),
                ChangeTime = (ulong)item.LastWriteTimeUtc.ToFileTimeUtc(),
            }));
        }
    }

    private static int Query(SafeFileHandle handle, out FspFileInfo info)
    {
        info = default;
        if (!Native.GetFileInformationByHandle(handle, out var raw))
            return LastStatus();
        info.FileAttributes = raw.Attributes;
        info.FileSize = (raw.Attributes & (uint)FileAttributes.Directory) != 0 ? 0 : ((ulong)raw.SizeHigh << 32) | raw.SizeLow;
        info.AllocationSize = RoundUp(info.FileSize);
        info.CreationTime = raw.Created;
        info.LastAccessTime = raw.Accessed;
        info.LastWriteTime = raw.Written;
        info.ChangeTime = raw.Written;
        // Одинаковый ноль у всех файлов читается как «это один и тот же файл».
        info.IndexNumber = ((ulong)raw.IndexHigh << 32) | raw.IndexLow;
        return STATUS_SUCCESS;
    }

    private static int Resize(SafeFileHandle handle, ulong size)
    {
        const int endOfFile = 6;
        var value = (long)size;
        return Native.SetLongInfo(handle, endOfFile, ref value, sizeof(long)) ? STATUS_SUCCESS : LastStatus();
    }

    internal static bool SetDisposition(SafeFileHandle handle, bool delete)
    {
        const int disposition = 4;
        var value = delete ? (byte)1 : (byte)0;
        return Native.SetByteInfo(handle, disposition, ref value, 1);
    }

    private static ulong RoundUp(ulong size) => (size + AllocationUnit - 1) / AllocationUnit * AllocationUnit;

    private static int LastStatus() => Status((uint)Marshal.GetLastWin32Error());

    // Этих кодов WinFsp не знает и отдаёт программе мусор. OBS из-за 80 не запускался: он создаёт папку,
    // которая уже есть, и ждёт обычного ответа «уже есть».
    internal static int Status(uint error) => error switch
    {
        80 => unchecked((int)0xC0000035), // STATUS_OBJECT_NAME_COLLISION
        39 => unchecked((int)0xC000007F), // STATUS_DISK_FULL
        225 => unchecked((int)0xC0000906), // STATUS_VIRUS_INFECTED
        303 => unchecked((int)0xC0000056), // STATUS_DELETE_PENDING
        _ => NtStatusFromWin32(error),
    };
}
