using System.IO;

namespace PawsOff.App;

public static class EmergencyCommand
{
    /// <summary>
    /// Через cmd /c: такая строка одинаково работает в PowerShell и в командной строке. Просто путь в
    /// кавычках PowerShell посчитал бы текстом.
    /// </summary>
    public static string Text { get; } = For(AppContext.BaseDirectory);

    public static string For(string folder) => $"cmd /c \"{Path.Combine(folder, "PawsOff.Service.exe")}\" --recover";
}
