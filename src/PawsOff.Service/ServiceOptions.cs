namespace PawsOff.Service;

/// <summary>Ключи командной строки. Всё, кроме --console, действует только в консольном режиме.</summary>
public sealed record ServiceOptions
{
    public bool Console { get; init; }
    public string PipeName { get; init; } = Ipc.PipeNames.Default;
    public required string AppPath { get; init; }
    public required string DataDirectory { get; init; }
    /// <summary>Тома охраны. Отдельно от данных: сюда обычные программы заходят.</summary>
    public string MountDirectory { get; init; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PawsOffMnt");
    public TimeSpan? DemoInterval { get; init; }
    public string? Error { get; init; }

    public static ServiceOptions Parse(string[] args)
    {
        var console = args.Contains("--console");
        var options = new ServiceOptions
        {
            Console = console,
            AppPath = Path.Combine(AppContext.BaseDirectory, "PawsOff.App.exe"),
            DataDirectory = console
                ? Path.Combine(Path.GetTempPath(), "PawsOff-console")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PawsOff"),
        };
        // Настоящая служба не берёт путь к приложению и данным из командной строки.
        if (!console)
            return options;

        for (var i = 0; i < args.Length; i++)
        {
            var value = i + 1 < args.Length ? args[i + 1] : null;
            switch (args[i])
            {
                case "--console":
                    continue;
                case "--app" when value is not null:
                    options = options with { AppPath = Path.GetFullPath(value) };
                    break;
                case "--data" when value is not null:
                    options = options with { DataDirectory = Path.GetFullPath(value) };
                    break;
                case "--pipe" when value is not null:
                    options = options with { PipeName = value };
                    break;
                case "--demo-interval" when int.TryParse(value, out var seconds) && seconds > 0:
                    options = options with { DemoInterval = TimeSpan.FromSeconds(seconds) };
                    break;
                default:
                    return options with { Error = $"Непонятный ключ: {args[i]}" };
            }

            i++;
        }

        return options;
    }
}
