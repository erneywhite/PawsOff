namespace PawsOff.Protection;

/// <summary>
/// Параметр, без которого программу нельзя пускать к её же файлам. Phoenix, запущенный без «--secrets file»,
/// сам выносит вход из закрытой папки туда, где его читают все.
/// </summary>
internal static class LaunchRule
{
    /// <param name="rule">«--ключ значение».</param>
    public static bool Holds(string? line, string rule)
    {
        if (line is null || rule.Split(' ') is not [var key, var value])
            return false;
        // Всё после «--» программа параметрами не считает: такая ссылка нас не обманет.
        var arguments = WindowsSources.Split(line).Skip(1).TakeWhile(a => a != "--").ToArray();
        var values = arguments.Select((a, i) => a.Equals(key, StringComparison.Ordinal) ? arguments.ElementAtOrDefault(i + 1) ?? ""
            : a.StartsWith(key + "=", StringComparison.Ordinal) ? a[(key.Length + 1)..] : null).OfType<string>().ToArray();
        // Два разных значения: какое победит, не гадаем.
        return values is [var only] && only.Equals(value, StringComparison.Ordinal);
    }
}
