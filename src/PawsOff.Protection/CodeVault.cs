using Fsp;
using Microsoft.Win32.SafeHandles;
using PawsOff.Core;

namespace PawsOff.Protection;

/// <summary>
/// Скрипты, из которых программа собирает своё окно. Подписи у них нет, а работают они внутри программы и видят её вход.
/// Читать их может кто угодно, менять только сама программа.
/// Обновление Steam переносит новые файлы из временной папки в рабочую, а между томами Windows не переносит. Поэтому на
/// томе лежат обе, и ссылок тоже две.
/// </summary>
internal sealed class CodeVault(string home, string folder, string? staging, string real, string mount, Func<int, string, uint, bool> allow) : IDisposable
{
    private const string Main = "main", New = "new";

    private readonly string _view = Path.Combine(home, folder);
    private readonly string? _staging = staging is null ? null : Path.Combine(home, staging);
    private FileSystemHost? _host;
    private GuardedVolume? _volume;
    private readonly List<SafeFileHandle> _links = [];

    private string Stored => Path.Combine(real, Main);

    /// <summary>Меняют ли файл с такими правами. Всё, чего нет в списке чтения, считаем изменением: и удаление, и смену прав.</summary>
    internal static bool IsChange(uint access) => (access & ~Native.ReadOnlyAccess) != 0;

    /// <summary>Путь на томе, каким его знает человек.</summary>
    internal string Shown(string name) =>
        name.StartsWith('\\' + New, StringComparison.OrdinalIgnoreCase) && _staging is not null ? _staging + name[(New.Length + 1)..]
        : name.StartsWith('\\' + Main, StringComparison.OrdinalIgnoreCase) ? _view + name[(Main.Length + 1)..] : _view;

    /// <summary>Папка есть, но мы её ещё не забрали или уже вернули.</summary>
    public bool CanTake => Directory.Exists(Stored) || Directory.Exists(_view);

    public bool IsAlive => _host is not null && Native.GetFileAttributes(mount) != Native.InvalidAttributes
        && Leads(_view, Main) && (_staging is null || Leads(_staging, New));

    private bool Leads(string link, string target) =>
        string.Equals(SystemFolders.LinkTarget(link), Path.Combine(mount, target), StringComparison.OrdinalIgnoreCase);

    /// <summary>Забрать папку, если она ещё на месте, и поднять том. Программа в это время должна быть закрыта.</summary>
    public void Raise()
    {
        SystemFolders.EnsurePrivate(Path.GetDirectoryName(real)!);
        SystemFolders.EnsurePrivate(real);
        // Есть в хранилище: перенесли раньше, а права могли раздать не до конца.
        if (Directory.Exists(Stored))
            VaultTake.Seal(Stored);
        else
            VaultTake.Run(_view, Stored);
        Directory.CreateDirectory(Path.Combine(real, New));

        WinFspGuard.EnsureDriver();
        if (Native.GetFileAttributes(mount) != Native.InvalidAttributes)
            Native.RemoveDirectory(mount);
        _volume = new GuardedVolume(real, null, allow);
        _host = new FileSystemHost(_volume) { FileSystemName = "PawsOff" };
        var status = _host.Mount(mount, null, false, 0);
        if (status < 0)
            throw new IOException($"Том не поднялся, 0x{status:X8}");
        Link(_view, Main);
        if (_staging is not null)
            Link(_staging, New);
    }

    private void Link(string path, string target)
    {
        SystemFolders.CreateFolder(Path.GetDirectoryName(path)!);
        using var parent = SystemFolders.HoldParent(path);
        if (!Leads(path, target))
        {
            if (Native.GetFileAttributes(path) != Native.InvalidAttributes)
                Directory.Move(path, $"{path}.foreign-{DateTime.Now:yyyyMMdd-HHmmss}");
            SystemFolders.CreateLink(path, Path.Combine(mount, target));
        }

        // Программа чистит временную папку за собой и снесла бы ссылку.
        _links.Add(SystemFolders.HoldLink(path));
        if (!Leads(path, target))
            throw new IOException($"Ссылка ведёт не туда: {path}");
    }

    public void Lower()
    {
        _links.ForEach(l => l.Dispose());
        _links.Clear();
        _host?.Unmount();
        _host?.Dispose();
        _host = null;
        _volume?.CloseLeft();
        _volume = null;
    }

    /// <summary>Вернуть всё, как было. Том после этого снят.</summary>
    public RecoveryProblem? Restore()
    {
        Lower();
        if (_staging is not null && Leads(_staging, New))
            Native.RemoveDirectory(_staging);
        if (VaultRestore.Run(Stored, _view, Path.Combine(mount, Main), wasTaken: true) is { } problem)
            return problem;
        try
        {
            // Во временной папке только недокачанное обновление: программа скачает его снова.
            if (Directory.Exists(real))
                Directory.Delete(real, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Пустая папка в хранилище никому не мешает.
        }

        return null;
    }

    public void Dispose() => Lower();
}
