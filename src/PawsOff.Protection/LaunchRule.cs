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

    /// <summary>
    /// С каким из запрещённых параметров запущена программа. Черточек перед именем может быть одна, две или косая черта,
    /// регистр браузеры не различают, а «--» Firefox концом параметров не считает.
    /// shortcut: то же самое можно попросить переменной окружения, её не смотрим. Закрыть до публичной сборки.
    /// </summary>
    /// <returns>null, если всё в порядке.</returns>
    public static string? Forbidden(string? line, IReadOnlyList<string> names)
    {
        if (line is null)
            return "?";
        var arguments = WindowsSources.Split(line).Skip(1).ToArray();
        // Помощникам Firefox сам передаёт папки со своим кодом. Без него такой помощник ничего не делает.
        if (arguments is ["-contentproc", ..])
            return null;
        return arguments.Where(a => a.Length > 1 && a[0] is '-' or '/')
            .Select(a => a.TrimStart('-', '/').Split('=')[0])
            .FirstOrDefault(a => names.Contains(a, StringComparer.OrdinalIgnoreCase));
    }
}
