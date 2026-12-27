using PawsOff.Core;
using PawsOff.Ipc;

namespace PawsOff.App;

public sealed record AppOptions(bool Demo, TimeSpan DemoInterval, string PipeName, bool RequireSystemServer, bool FromService = false, bool Open = false, bool Wizard = false, bool Moved = false, bool OpenSafe = false, bool Take = false, bool Setup = false,
    bool Remove = false, bool LeaveSafe = false, bool Forget = false, bool ForgetAll = false)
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
                // Показать мастер первого запуска на выдуманных данных.
                case "--wizard":
                    options = options with { Demo = true, Wizard = true };
                    break;
                // Показать алерт о переезде на выдуманных данных.
                case "--moved":
                    options = options with { Demo = true, Moved = true };
                    break;
                // Окно запустила служба: сразу в трей, и за единственность отвечает она.
                case "--service":
                    options = options with { FromService = true };
                    break;
                // Щёлкнули по ярлыку в закрытом сейфе.
                case "--open-safe":
                    options = options with { OpenSafe = true };
                    break;
                // Запустил пускач установщика.
                case "--setup":
                    options = options with { Setup = true };
                    break;
                // Запустил пускач из папки программы.
                case "--remove":
                    options = options with { Remove = true };
                    break;
                // Удаление просит расшифровать сейф: сделать это может только окно хозяина.
                case "--leave-safe":
                    options = options with { LeaveSafe = true };
                    break;
                // Удаление просит убрать следы из профиля, со вторым и настройки окна.
                case "--forget":
                    options = options with { Forget = true };
                    break;
                case "--forget-all":
                    options = options with { Forget = true, ForgetAll = true };
                    break;
                // Проводник отдаёт файлы для сейфа.
                case SafeMenu.Take:
                    options = options with { Take = true };
                    break;
                // Охрану включили снова, открыв программу: человек ждёт окно.
                case "--open":
                    options = options with { Open = true };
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
