namespace PawsOff.Setup;

/// <summary>Ставит файлы программы: копирует рядом, потом меняет папки местами. Прежние файлы целы, пока всё не кончится.</summary>
public sealed class ProgramFolder(string source, string target)
{
    private readonly string _new = target + ".new", _old = target + ".old";

    public static long SizeOf(string folder) =>
        new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);

    public void Install(SetupContext context)
    {
        Copy(context);
        Swap(context);
    }

    /// <summary>Положить новые файлы рядом. Прежняя программа при этом работает.</summary>
    public void Copy(SetupContext context)
    {
        var files = Directory.GetFiles(source, "*", SearchOption.AllDirectories);
        var total = Math.Max(1, files.Sum(f => new FileInfo(f).Length));
        // Запас, чтобы не забить диск Windows под завязку.
        const long spare = 200L << 20;
        if (new DriveInfo(Path.GetPathRoot(target)!).AvailableFreeSpace < total + spare)
            throw new SetupException(SetupProblem.NoSpace, $"нужно {(total + spare) >> 20} МБ");

        Remove(_new);
        context.OnFail("новые файлы", () => Remove(_new));
        foreach (var folder in Directory.GetDirectories(source, "*", SearchOption.AllDirectories).Prepend(source))
            Directory.CreateDirectory(Path.Combine(_new, Path.GetRelativePath(source, folder)));
        long done = 0;
        foreach (var file in files)
        {
            context.Stop.ThrowIfCancellationRequested();
            var copy = Path.Combine(_new, Path.GetRelativePath(source, file));
            File.Copy(file, copy);
            var size = new FileInfo(file).Length;
            if (new FileInfo(copy).Length != size)
                throw new IOException("Файл скопировался не целиком: " + copy);
            context.Progress((double)(done += size) / total);
        }
    }

    /// <summary>Поменять папки местами. Из прежней уже никто не должен работать.</summary>
    public void Swap(SetupContext context)
    {
        // Прошлое обновление оборвалось, когда прежнюю папку уже убрали, а новую ещё не поставили.
        if (!Directory.Exists(target) && Directory.Exists(_old))
            Directory.Move(_old, target);
        Remove(_old);
        if (Directory.Exists(target))
        {
            MovePatiently(target, _old);
            context.OnFail("прежние файлы", () => Directory.Move(_old, target));
        }

        MovePatiently(_new, target);
        context.OnFail("папка программы", () => Remove(target));
    }

    // Антивирус и только что закрытые программы держат файлы ещё немного.
    private static void MovePatiently(string from, string to)
    {
        for (var i = 0; ; i++)
        {
            try
            {
                Directory.Move(from, to);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && i < 20)
            {
                Thread.Sleep(250);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new SetupException(SetupProblem.FileInUse, $"{from}: {ex.Message}");
            }
        }
    }

    /// <summary>Всё вышло, прежние файлы больше не нужны.</summary>
    public void Forget() => Remove(_old);

    private static readonly EnumerationOptions Everything = new() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };

    /// <summary>По ссылкам внутрь не заходит: Windows снимает саму ссылку.</summary>
    internal static void Remove(string folder)
    {
        for (var i = 0; Directory.Exists(folder); i++)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder, "*", Everything))
                    File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(folder, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && i < 20)
            {
                // Антивирус и только что закрытый процесс держат файлы ещё немного.
                Thread.Sleep(250);
            }
        }
    }
}
