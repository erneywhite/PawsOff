using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PawsOff.Protection;

/// <summary>
/// Папка хранилища. Служба работает от SYSTEM, а в папке могла лежать ссылка наружу ещё до охраны: по пути через
/// неё открылся бы любой файл компьютера. FILE_FLAG_OPEN_REPARSE_POINT смотрит только на последнюю часть пути,
/// поэтому у каждого открытого файла сверяем, где он лежит на самом деле.
/// Новых ссылок через том не создать, так что между проверкой и действием путь не поменяется.
/// </summary>
internal sealed class VaultRoot
{
    private const int AccessDenied = 5;
    private readonly string _root, _final;

    public VaultRoot(string root)
    {
        // Префикс отключает разбор пути: имя с точкой на конце не превратится в другое.
        _root = @"\\?\" + Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        using var handle = Raw(_root, Native.ReadAttributes, Native.OpenExisting, 0);
        _final = handle.IsInvalid ? throw new IOException($"Не открывается: {root}", Native.LastError()) : VaultTake.FinalPath(handle);
    }

    /// <returns>Описатель; если он недействителен, причина лежит в последней ошибке Windows.</returns>
    public SafeFileHandle Open(string name, uint access) => Check(Raw(_root + name, access, Native.OpenExisting, 0));

    public SafeFileHandle Create(string name, uint access, uint flags) =>
        // Сначала место: созданное снаружи пришлось бы удалять.
        HasSafeParent(name) ? Check(Raw(_root + name, access, Native.CreateNew, flags)) : Denied();

    public bool Move(string from, string to, bool replace)
    {
        using var source = Open(from, Native.ReadAttributes);
        if (source.IsInvalid)
            return false;
        if (HasSafeParent(to))
            return Native.MoveFileEx(_root + from, _root + to, replace ? 1u : 0u);
        Marshal.SetLastPInvokeError(AccessDenied);
        return false;
    }

    /// <summary>Где папка лежит сейчас: пока она открыта, её или родителя могли переименовать.</summary>
    /// <returns>null, если она уже не внутри.</returns>
    public string? Locate(SafeFileHandle handle) => IsInside(handle, out var path) ? @"\\?\" + path : null;

    /// <summary>То же место, но от корня тома; пусто для самого корня.</summary>
    public string? Inside(SafeFileHandle handle) => IsInside(handle, out var path) ? path[_final.Length..] : null;

    public bool IsRoot(string located) => located.Length == _final.Length + 4;

    private bool HasSafeParent(string name)
    {
        // Здесь по ссылке переходим: родитель может оказаться ссылкой сам, а нужно то место, где появится файл.
        using var parent = Native.CreateFile(_root + name[..Math.Max(0, name.LastIndexOf('\\'))], Native.ReadAttributes, Native.ShareAll, IntPtr.Zero,
            Native.OpenExisting, Native.BackupSemantics, IntPtr.Zero);
        // Нет родителя: пусть Windows ответит на само действие, создать она всё равно не сможет.
        return parent.IsInvalid || IsInside(parent, out _);
    }

    private bool IsInside(SafeFileHandle handle, out string path)
    {
        try
        {
            path = VaultTake.FinalPath(handle);
        }
        catch (IOException)
        {
            path = "";
            return false;
        }

        return path.StartsWith(_final, StringComparison.OrdinalIgnoreCase) && (path.Length == _final.Length || path[_final.Length] == '\\');
    }

    private SafeFileHandle Check(SafeFileHandle handle)
    {
        if (handle.IsInvalid)
            return handle;
        if (IsInside(handle, out _))
            return handle;
        handle.Dispose();
        return Denied();
    }

    private static SafeFileHandle Denied()
    {
        Marshal.SetLastPInvokeError(AccessDenied);
        return new SafeFileHandle(new IntPtr(-1), false);
    }

    private static SafeFileHandle Raw(string path, uint access, uint disposition, uint flags) =>
        Native.CreateFile(path, access, Native.ShareAll, IntPtr.Zero, disposition, Native.BackupSemantics | Native.OpenReparsePoint | flags, IntPtr.Zero);
}
