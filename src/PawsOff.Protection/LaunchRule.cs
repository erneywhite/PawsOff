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

    /// <summary>Какая из запрещённых переменных задана. Пустая не считается: программы её не замечают.</summary>
    /// <param name="block">Строки «ИМЯ=значение»; null, если прочитать не вышло.</param>
    public static string? ForbiddenVariable(IReadOnlyList<string>? block, IReadOnlyList<string> names)
    {
        if (block is null)
            return "?";
        // Имя может начинаться со знака равенства: так Windows хранит текущие папки дисков.
        return block.Where(v => v.IndexOf('=', Math.Min(1, v.Length)) is > 0 and var cut && cut < v.Length - 1)
            .Select(v => v[..v.IndexOf('=', 1)]).FirstOrDefault(v => names.Contains(v, StringComparer.OrdinalIgnoreCase));
    }
}
