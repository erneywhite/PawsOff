using System.Globalization;

namespace PawsOff.Hosting;

/// <summary>
/// Разрешение заменить файлы программы, данное по PIN. Его надо пережить и новому стражу: включи он самозащиту сразу,
/// вернуть прежнюю версию при сбое было бы нельзя. Файл лежит там, куда пишет только SYSTEM, поэтому администратор
/// без PIN себе такого не выпишет.
/// </summary>
public sealed class UpdatePermit(string path, TimeProvider? time = null)
{
    public static readonly TimeSpan Limit = TimeSpan.FromMinutes(10);
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    // Время с включения компьютера: перевод часов его не меняет, а после перезагрузки разрешение уже не нужно.
    private long Now => _time.GetTimestamp() / (_time.TimestampFrequency / 1000);

    /// <summary>Сколько ещё действует; ноль, если не дано.</summary>
    public TimeSpan Left
    {
        get
        {
            try
            {
                if (File.Exists(path) && long.TryParse(File.ReadAllText(path), CultureInfo.InvariantCulture, out var given)
                    && TimeSpan.FromMilliseconds(Now - given) is var passed && passed >= TimeSpan.Zero && passed < Limit)
                    return Limit - passed;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            return TimeSpan.Zero;
        }
    }

    public void Give() => File.WriteAllText(path, Now.ToString(CultureInfo.InvariantCulture));

    public void Take() => File.Delete(path);
}
