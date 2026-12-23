using PawsOff.Ipc;

namespace PawsOff.App;

public sealed record AppOptions(bool Demo, TimeSpan DemoInterval, string PipeName, bool RequireSystemServer)
{
    public static AppOptions Parse(string[] args)
    {
        var options = new AppOptions(false, TimeSpan.FromSeconds(30), PipeNames.Default, true);
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--demo":
                    options = options with { Demo = true };
                    break;
                case "--demo-interval" when i + 1 < args.Length && int.TryParse(args[i + 1], out var s) && s > 0:
                    options = options with { DemoInterval = TimeSpan.FromSeconds(s) };
                    i++;
                    break;
#if DEBUG
                // Только в отладочной сборке: иначе чужая программа запустит приложение со своим
                // каналом и будет показывать «всё спокойно».
                case "--insecure-pipe":
                    options = options with { RequireSystemServer = false };
                    break;
                case "--pipe" when i + 1 < args.Length:
                    options = options with { PipeName = args[++i] };
                    break;
#endif
            }
        }

        return options;
    }
}
