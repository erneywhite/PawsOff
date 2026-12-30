using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PawsOff.Protection;

internal static class Native
{
    public const uint GenericRead = 0x80000000, Execute = 0x20, Synchronize = 0x100000, Delete = 0x10000,
        WriteDac = 0x40000, WriteOwner = 0x80000, ReadControl = 0x20000,
        ReadAttributes = 0x80, WriteAttributes = 0x100;
    /// <summary>Чтение, запуск и ожидание: с такими правами файл не изменить.</summary>
    public const uint ReadOnlyAccess = 0x1200A9;
    public const uint ShareRead = 1, ShareWrite = 2, ShareDelete = 4, ShareAll = 7;
    public const uint CreateNew = 1, OpenExisting = 3;
    public const uint BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000, PosixSemantics = 0x01000000;
    public const uint InvalidAttributes = 0xFFFFFFFF;

    public const int ProcessTerminate = 0x1, ProcessVmRead = 0x10, ProcessQuery = 0x400, ProcessQueryLimited = 0x1000,
        ProcessSuspendResume = 0x800, ProcessSynchronize = 0x100000;

    [DllImport("kernel32")]
    public static extern int GetProcessId(SafeProcessHandle process);

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateFileW")]
    public static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "GetFileAttributesW")]
    public static extern uint GetFileAttributes(string path);

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetFileAttributesW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetFileAttributes(string path, uint attributes);

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "MoveFileExW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool MoveFileEx(string from, string to, uint flags);

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "RemoveDirectoryW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool RemoveDirectory(string path);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateDirectoryW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CreateDirectory(string path, IntPtr security);

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "GetFinalPathNameByHandleW")]
    public static extern int GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder buffer, int size, int flags);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DeviceIoControl(SafeFileHandle file, uint code, byte[]? input, int inputSize, byte[]? output, int outputSize, out int returned, IntPtr overlapped);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct FileInformation
    {
        public uint Attributes;
        public ulong Created, Accessed, Written;
        public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation info);

    [StructLayout(LayoutKind.Sequential)]
    public struct BasicInfo
    {
        public ulong Created, Accessed, Written, Changed;
        public uint Attributes;
    }

    [DllImport("kernel32", SetLastError = true, EntryPoint = "GetFileInformationByHandleEx")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetBasicInfo(SafeFileHandle file, int infoClass, out BasicInfo info, int size);

    [DllImport("kernel32", SetLastError = true, EntryPoint = "SetFileInformationByHandle")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetBasicInfo(SafeFileHandle file, int infoClass, ref BasicInfo info, int size);

    [DllImport("kernel32", SetLastError = true, EntryPoint = "SetFileInformationByHandle")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetLongInfo(SafeFileHandle file, int infoClass, ref long info, int size);

    [DllImport("kernel32", SetLastError = true, EntryPoint = "SetFileInformationByHandle")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetByteInfo(SafeFileHandle file, int infoClass, ref byte info, int size);

    [DllImport("kernel32", SetLastError = true, EntryPoint = "SetFileInformationByHandle")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetInfo(SafeFileHandle file, int infoClass, byte[] info, int size);

    [DllImport("advapi32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetKernelObjectSecurity(SafeFileHandle file, uint what, byte[] descriptor);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr FindFirstVolume(System.Text.StringBuilder name, int length);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FindNextVolume(IntPtr search, System.Text.StringBuilder name, int length);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FindVolumeClose(IntPtr search);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern int QueryDosDevice(string name, System.Text.StringBuilder target, int length);

    [DllImport("advapi32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetKernelObjectSecurity(SafeFileHandle file, uint what, byte[] descriptor, int length, out int needed);

    [DllImport("ntdll")]
    public static extern int RtlAdjustPrivilege(int privilege, [MarshalAs(UnmanagedType.U1)] bool enable, [MarshalAs(UnmanagedType.U1)] bool thread, [MarshalAs(UnmanagedType.U1)] out bool before);

    [DllImport("kernel32", SetLastError = true)]
    public static extern SafeProcessHandle OpenProcess(int access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool QueryFullProcessImageName(SafeProcessHandle process, int flags, StringBuilder buffer, ref int size);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ProcessIdToSessionId(int pid, out int session);

    [DllImport("kernel32")]
    public static extern int WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WTSQueryUserToken(int session, out SafeAccessTokenHandle token);

    [DllImport("ntdll")]
    public static extern int NtSuspendProcess(SafeProcessHandle process);

    [DllImport("ntdll")]
    public static extern int NtResumeProcess(SafeProcessHandle process);

    [DllImport("ntdll")]
    public static extern int NtQueryInformationProcess(SafeProcessHandle process, int infoClass, ref IntPtr value, int size, IntPtr returned);

    [DllImport("ntdll")]
    public static extern int NtQueryInformationProcess(SafeProcessHandle process, int infoClass, [Out] long[] value, int size, out int returned);

    [DllImport("advapi32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ReadProcessMemory(SafeProcessHandle process, nint address, [Out] byte[] buffer, nint size, out nint read);

    [StructLayout(LayoutKind.Sequential)]
    public struct MemoryInfo
    {
        public IntPtr Base, Allocation;
        public int AllocationProtect, Partition;
        public IntPtr Size;
        public int State, Protect, Type, Padding;
    }

    [DllImport("kernel32", SetLastError = true)]
    public static extern IntPtr VirtualQueryEx(SafeProcessHandle process, IntPtr address, out MemoryInfo info, IntPtr size);

    [DllImport("psapi", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "GetMappedFileNameW")]
    public static extern int GetMappedFileName(SafeProcessHandle process, IntPtr address, StringBuilder buffer, int size);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct ProcessEntry
    {
        public int Size, Usage, Pid;
        public IntPtr Heap;
        public int Module, Threads, Parent, Priority, Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Exe;
    }

    [DllImport("kernel32", SetLastError = true)]
    public static extern IntPtr CreateToolhelp32Snapshot(int flags, int pid);

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool Process32First(IntPtr snapshot, ref ProcessEntry entry);

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry entry);

    [DllImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseHandle(IntPtr handle);

    [DllImport("iphlpapi")]
    public static extern int GetExtendedTcpTable(IntPtr table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool order, int family, int tableClass, int reserved);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct TrustFile
    {
        public int Size;
        [MarshalAs(UnmanagedType.LPWStr)] public string Path;
        public IntPtr File, Subject;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TrustData
    {
        public int Size;
        public IntPtr Policy, Sip;
        public int Ui, Revocation, Choice;
        public IntPtr Info;
        public int State;
        public IntPtr StateData, Url;
        public int Flags, UiContext;
        public IntPtr SignatureSettings;
    }

    [DllImport("wintrust")]
    public static extern uint WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);

    [DllImport("wintrust")]
    public static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);

    [DllImport("wintrust")]
    public static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr data, int index, [MarshalAs(UnmanagedType.Bool)] bool counter, int counterIndex);

    [DllImport("wintrust")]
    public static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, int index);

    [DllImport("wintrust", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CryptCATAdminAcquireContext2(out IntPtr admin, IntPtr subsystem, string algorithm, IntPtr policy, int flags);

    [DllImport("wintrust", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CryptCATAdminCalcHashFromFileHandle2(IntPtr admin, SafeFileHandle file, ref int size, byte[]? hash, int flags);

    [DllImport("wintrust", SetLastError = true)]
    public static extern IntPtr CryptCATAdminEnumCatalogFromHash(IntPtr admin, byte[] hash, int size, int flags, IntPtr previous);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct CatalogInfo
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Path;
    }

    [DllImport("wintrust", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CryptCATCatalogInfoFromContext(IntPtr catalog, ref CatalogInfo info, int flags);

    [DllImport("wintrust")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CryptCATAdminReleaseCatalogContext(IntPtr admin, IntPtr catalog, int flags);

    [DllImport("wintrust")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CryptCATAdminReleaseContext(IntPtr admin, int flags);

    public static Win32Exception LastError() => new(Marshal.GetLastWin32Error());
}
