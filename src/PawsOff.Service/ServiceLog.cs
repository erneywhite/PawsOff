namespace PawsOff.Service;

/// <summary>Служебный журнал. Вырос до мегабайта: прежний уходит в .old.</summary>
public sealed class ServiceLog(string path)
{
    private const long Limit = 1 << 20;
    private readonly Lock _gate = new();

    public void Write(string text)
    {
        lock (_gate)
        {
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length > Limit)
                    File.Move(path, path + ".old", overwrite: true);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {text}{Environment.NewLine}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Диск полон: охрана важнее записи.
            }
        }
    }
}
