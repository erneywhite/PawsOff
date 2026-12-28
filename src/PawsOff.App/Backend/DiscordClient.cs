using System.IO;
using PawsOff.App.ViewModels;

namespace PawsOff.App.Backend;

/// <summary>
/// Какой Discord стоит у человека. Старый клиент обновляется до Phoenix в той же папке, и на диске после этого лежат оба.
/// Только для надписей: прочитанное здесь может подменить любая программа, решать по нему, кого пускать, нельзя.
/// </summary>
/// <param name="IsPhoenix">Сейчас открывается новый клиент.</param>
/// <param name="HasOld">Старый клиент лежит на диске.</param>
/// <param name="HasPhoenix">Новый лежит на диске. Доступен он не всем.</param>
public sealed record DiscordClient(bool IsPhoenix, string Version, bool IsOpen, bool HasOld, bool HasPhoenix)
{
    public const string Id = "discord";
    private const string New = "phoenix-", Old = "app-";

    private static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Discord");

    public static DiscordClient? OnThisComputer() => Look(Root, Running);

    /// <param name="running">Пути открытых процессов Discord.</param>
    /// <returns>null, если Discord здесь нет.</returns>
    public static DiscordClient? Look(string root, Func<IEnumerable<string>> running)
    {
        var (phoenix, old) = (Newest(root, New), Newest(root, Old));
        if (phoenix is null && old is null)
            return null;
        // Открытый говорит точнее настроек. Открыты оба: тогда как решил бы сам Discord.
        var open = running().Select(p => Path.GetRelativePath(root, p).Split(Path.DirectorySeparatorChar)[0]).ToArray();
        var (opensPhoenix, opensOld) = (open.Any(f => f.StartsWith(New, StringComparison.OrdinalIgnoreCase)), open.Any(f => f.StartsWith(Old, StringComparison.OrdinalIgnoreCase)));
        var isPhoenix = opensPhoenix != opensOld ? opensPhoenix : phoenix is not null && (old is null || Chosen(root) == "phoenix");
        return new(isPhoenix, (isPhoenix ? phoenix : old) ?? "", isPhoenix ? opensPhoenix : opensOld, old is not null, phoenix is not null);
    }

    /// <summary>Как назвать программу. Когда открывается Phoenix, просто «Discord» человек понял бы как «тот, что у меня».</summary>
    public static string NameOf(string id, string name, DiscordClient? client) =>
        id == Id && client is { IsPhoenix: true } ? Loc.F("Discord_Old", name) : name;

    /// <summary>Что рассказать на странице программы.</summary>
    /// <param name="empty">Данных старого клиента в папке уже нет.</param>
    public IEnumerable<Fact> Facts(string id, bool empty = false)
    {
        // Без Phoenix Discord у человека один, и уточнять, какой именно, незачем.
        if (HasPhoenix)
        {
            var version = (IsPhoenix ? "Phoenix" : Loc.T("Client_Old")) + " " + Version;
            yield return new(Loc.T("Detail_Client"), Loc.F(IsOpen ? "Client_Open" : "Client_Quit", version));
        }

        if (id != Id)
            yield break;
        if (IsPhoenix)
            yield return new(Loc.T("Detail_WhyOld"), Loc.T(empty ? "Client_WhyEmpty" : "Client_WhyOld"));
        if (HasOld)
            yield return new(Loc.T("Detail_Loose"), Loc.T(IsPhoenix ? "Client_LooseLeft" : HasPhoenix ? "Client_Loose" : "Client_LooseUsual"));
    }

    /// <summary>
    /// Удалить старый клиент с диска: стоит открыть его без данных, и Phoenix завершит и свой вход. Удаляет обычный пользователь,
    /// а не мы: папка в его профиле, и ссылка вместо неё увела бы наши полные права куда угодно.
    /// </summary>
    /// <returns>false, если папка осталась.</returns>
    public static async Task<bool> RemoveOldAsync()
    {
        string[] Left() => OldFolders(Root);
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        foreach (var folder in Left())
            UserLaunch.Start(cmd, $"/d /c rd /s /q \"{folder}\"", hidden: true);
        for (var i = 0; i < 60 && Left().Length > 0; i++)
            await Task.Delay(500);
        return Left().Length == 0;
    }

    public static string[] OldFolders(string root)
    {
        try
        {
            return [.. Directory.EnumerateDirectories(root, Old + "*").Where(d => System.Version.TryParse(Path.GetFileName(d)[Old.Length..], out _))];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string? Newest(string root, string prefix)
    {
        try
        {
            return new DirectoryInfo(root).EnumerateDirectories(prefix + "*").Where(d => File.Exists(Path.Combine(d.FullName, "Discord.exe")))
                .Select(d => d.Name[prefix.Length..]).MaxBy(v => System.Version.TryParse(v, out var parsed) ? parsed : new Version());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Строка вида: distribution = "phoenix".
    private static string? Chosen(string root)
    {
        try
        {
            return File.ReadLines(Path.Combine(root, "launcher_settings.toml")).Take(50).Select(l => l.Split('=', 2))
                .Where(p => p.Length == 2 && p[0].Trim() == "distribution").Select(p => p[1].Trim().Trim('"')).FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static IEnumerable<string> Running()
    {
        foreach (var process in System.Diagnostics.Process.GetProcessesByName("Discord"))
        {
            using (process)
            {
                if (ProgramRestart.PathOf(process.Id) is { } path && path.StartsWith(Root + @"\", StringComparison.OrdinalIgnoreCase))
                    yield return path;
            }
        }
    }
}
