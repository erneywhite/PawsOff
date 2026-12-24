using System.IO.Enumeration;

namespace PawsOff.Core.Catalog;

/// <summary>Всё, что сканеру можно знать о диске: имена и атрибуты. Открыть файл через это нельзя.</summary>
public interface IScanFileSystem
{
    /// <summary>null, если такого пути нет.</summary>
    FileAttributes? GetAttributes(string path);

    /// <summary>Имена (без пути) всего, что лежит в папке.</summary>
    IEnumerable<string> GetNames(string directory);

    /// <summary>То же вместе с атрибутами и размером: для обхода диска, чтобы не спрашивать о каждом файле отдельно.</summary>
    IEnumerable<(string Name, FileAttributes Attributes, long Size)> GetEntries(string directory);
}

public sealed class PhysicalFileSystem : IScanFileSystem
{
    public FileAttributes? GetAttributes(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    public IEnumerable<string> GetNames(string directory) =>
        Directory.EnumerateFileSystemEntries(directory).Select(p => Path.GetFileName(p)!);

    public IEnumerable<(string Name, FileAttributes Attributes, long Size)> GetEntries(string directory) =>
        new FileSystemEnumerable<(string, FileAttributes, long)>(
            directory, (ref FileSystemEntry e) => (e.FileName.ToString(), e.Attributes, e.IsDirectory ? 0 : e.Length), new EnumerationOptions { AttributesToSkip = 0 });
}
