namespace PawsOff.Protection;

/// <summary>Файл, без которого не вернуть чужие данные. Пишем два одинаковых по очереди: обрыв питания испортит не больше одного.</summary>
internal static class TwinFile
{
    public const string Copy = ".bak";

    public static void Write(string path, ReadOnlySpan<byte> bytes)
    {
        foreach (var target in new[] { path, path + Copy })
            Replace(target, bytes);
    }

    public static void Replace(string target, ReadOnlySpan<byte> bytes)
    {
        using (var file = new FileStream(target + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            file.Write(bytes);
            file.Flush(flushToDisk: true);
        }

        File.Move(target + ".tmp", target, overwrite: true);
    }
}
