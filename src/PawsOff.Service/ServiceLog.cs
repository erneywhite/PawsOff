using System.Text;

namespace PawsOff.Service;

/// <summary>
/// Служебный журнал. Папка открыта только SYSTEM, а файл держим открытым: пока служба жива, его никто
/// не допишет, не подменит и не удалит, даже получив права на папку. Вырос до мегабайта: уходит в .old.
/// </summary>
public sealed class ServiceLog(string path, long limit = 1 << 20) : IDisposable
{
    private readonly Lock _gate = new();
    private FileStream? _file;

    public void Write(string text)
    {
        lock (_gate)
        {
            try
            {
                if (_file?.Length > limit)
                {
                    Close();
                    File.Move(path, path + ".old", overwrite: true);
                }

                _file ??= new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                _file.Write(Encoding.UTF8.GetBytes($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {text}{Environment.NewLine}"));
                _file.Flush();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Диск полон: охрана важнее записи.
                try
                {
                    Close();
                }
                catch (IOException)
                {
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
            Close();
    }

    private void Close()
    {
        var file = _file;
        _file = null;
        file?.Dispose();
    }
}
