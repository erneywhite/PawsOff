using PawsOff.Core;
using PawsOff.Core.Catalog;

namespace PawsOff.Protection;

/// <summary>Программа, на месте которой может стоять приманка.</summary>
/// <param name="Id">Как в каталоге: по нему окно берёт название.</param>
/// <param name="Place">Папка прямо в Roaming или Local.</param>
/// <param name="Signs">Папки установки: появилась такая, значит, человек ставит настоящую программу.</param>
/// <param name="Names">Имена exe самой программы и её установщика.</param>
/// <param name="Files">Что «лежит» в папке, с наименьшим и наибольшим размером.</param>
public sealed record DecoyPlan(string Id, string Place, IReadOnlyList<string> Signs, IReadOnlyList<string> Names, IReadOnlyList<(string Path, int Min, int Max)> Files)
{
    /// <summary>
    /// Берём только места, куда соседним программам лезть незачем: профили популярных браузеров читают другие браузеры
    /// ради импорта, а .ssh, .aws и .npmrc обычные инструменты.
    /// shortcut: пути установки остальных кошельков и мессенджеров не подтверждены, добавить после проверки в ВМ.
    /// </summary>
    public static IReadOnlyList<DecoyPlan> All { get; } =
    [
        new("exodus", @"%APPDATA%\Exodus", [@"%LOCALAPPDATA%\exodus"], ["exodus*"],
        [
            (@"exodus.wallet\seed.seco", 1_000, 1_100), (@"exodus.wallet\passphrase.json", 70, 90), (@"exodus.wallet\storage.seco", 30_000, 200_000),
            (@"exodus.wallet\twofactor.seco", 500, 700), ("Local State", 400, 900), ("Preferences", 100, 400), ("window-state.json", 90, 160),
        ]),
        new("signal", @"%APPDATA%\Signal", [@"%LOCALAPPDATA%\Programs\signal-desktop"], ["signal*"],
        [
            ("config.json", 250, 420), (@"sql\db.sqlite", 4_000_000, 60_000_000), ("Local State", 400, 900), ("Preferences", 100, 400), ("ephemeral.json", 100, 260),
        ]),
        new("filezilla", @"%APPDATA%\FileZilla", [@"%PROGRAMFILES%\FileZilla FTP Client", @"%PROGRAMFILES(X86)%\FileZilla FTP Client"], ["filezilla*"],
        [
            ("sitemanager.xml", 800, 6_000), ("recentservers.xml", 400, 3_000), ("filezilla.xml", 9_000, 14_000), ("layout.xml", 1_500, 3_000),
        ]),
        new("telegram", @"%APPDATA%\Telegram Desktop", [], ["telegram*", "tsetup*", "td-setup*", "tportable*"],
        [
            (@"tdata\key_datas", 388, 389), (@"tdata\D877F783D5D3EF8Cs", 900, 4_000), (@"tdata\D877F783D5D3EF8C\maps", 200, 900), (@"tdata\settingss", 1_500, 4_000),
        ]),
    ];

    public bool IsItsOwn(string exe) => Names.Any(n => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(n, Path.GetFileName(exe)));

    /// <param name="name">Путь внутри тома, с черты.</param>
    public bool IsFolder(string name) =>
        name is "\\" || Files.Any(f => f.Path.StartsWith(name.TrimStart('\\') + '\\', StringComparison.OrdinalIgnoreCase));
}

/// <summary>Приманка, которая стоит.</summary>
/// <param name="Born">Когда её «создала» программа.</param>
public sealed record PlacedDecoy(string Id, string UserSid, string ViewPath, DateTimeOffset Since, DateTimeOffset Born);

/// <param name="Created">По времени узнаём, что папка та же самая.</param>
public sealed record LeftFolder(string Path, DateTime Created);

public sealed record DecoyState
{
    public bool Enabled { get; init; } = true;

    /// <summary>Сколько приманок на этом компьютере; 0, пока не решили.</summary>
    public int Count { get; init; }
    public DateTimeOffset NextChange { get; init; }
    public IReadOnlyList<PlacedDecoy> Placed { get; init; } = [];

    /// <summary>Пустые папки, оставленные на месте ушедших приманок.</summary>
    public IReadOnlyList<LeftFolder> Left { get; init; } = [];

    /// <summary>Каким должен стать набор. Меняем по одной: пропади все сразу, это бросилось бы в глаза.</summary>
    /// <param name="free">Программы, чьи места сейчас пусты.</param>
    /// <param name="folder">Куда ставить.</param>
    public DecoyState Next(IReadOnlyList<string> free, string user, Func<string, string> folder, DateTimeOffset now, Random random)
    {
        var count = Count > 0 ? Count : Pick(2, Math.Min(6, DecoyPlan.All.Count - 1));
        var (placed, next) = (Placed.ToList(), NextChange);
        PlacedDecoy? gone = null;
        if (now >= next)
        {
            if (placed.Count >= count)
            {
                gone = placed.MinBy(p => p.Since)!;
                placed.Remove(gone);
            }

            next = now.AddDays(Pick(14, 42));
        }

        // Ту, что только что убрали, ставим обратно, если других нет.
        var candidates = free.Where(f => placed.All(p => p.Id != f)).OrderBy(f => f == gone?.Id).ThenBy(_ => random.Next()).ToList();
        foreach (var id in candidates.Take(count - placed.Count))
            placed.Add(id == gone?.Id ? gone : new(id, user, folder(id), now, now.AddDays(-Pick(40, 400)).AddSeconds(-Pick(0, 86_400))));
        return this with { Count = count, NextChange = next, Placed = placed };

        int Pick(int from, int to) => random.Next(from, Math.Max(from, to) + 1);
    }
}

public enum DecoyAnswer
{
    /// <summary>Список папки, размеры и даты: так делают и измерители места.</summary>
    Pass,
    Deny,
    /// <summary>Просят содержимое файла.</summary>
    Theft,
    /// <summary>Пишут или удаляют: место понадобилось человеку, приманка уходит.</summary>
    Leave,
}

public static class DecoyRule
{
    private const uint Read = 0x1, Execute = 0x20;
    // Запись, дозапись, удаление вложенного, удаление, смена прав и владельца. У папки те же биты значат «добавить файл или папку».
    private const uint Change = 0x2 | 0x4 | 0x40 | 0x10000 | 0x40000 | 0x80000;
    private const uint Attributes = 0x10 | 0x100;

    public static DecoyAnswer Of(bool folder, uint access) =>
        (access & (Change | GuardedVolume.Creating)) != 0 ? DecoyAnswer.Leave
        : !folder && (access & (Read | Execute)) != 0 ? DecoyAnswer.Theft
        : (access & Attributes) != 0 ? DecoyAnswer.Deny : DecoyAnswer.Pass;

    /// <summary>
    /// Кого останавливать. Прочитать файл могли чужими руками: cmd, PowerShell, xcopy. Тогда ищем выше первую программу
    /// без подписи, а если её нет, берём самый верхний из интерпретаторов: он и выполняет сценарий.
    /// </summary>
    /// <returns>По очереди: не остановился первый, берём следующего.</returns>
    public static IReadOnlyList<int> Culprits(int pid)
    {
        if (PathOf(pid) is not { } path || !IsHand(path))
            return [pid];
        var host = TheftSignsReader.IsRunner(path) ? pid : (int?)null;
        var parents = Processes.Parents();
        int? master = null;
        for (var (at, step) = (pid, 0); step < 8 && parents.TryGetValue(at, out var parent) && parent > 4 && Processes.StartedAfter(at, parent); at = parent, step++)
        {
            if (PathOf(parent) is not { } above)
                break;
            if (IsHand(above))
            {
                if (TheftSignsReader.IsRunner(above))
                    host = parent;
                continue;
            }

            if (!Signatures.IsInstalled(above) && Signatures.Look(above, TimeSpan.FromSeconds(3)).Unsigned)
                master = parent;
            break;
        }

        return [.. new[] { master, host, pid }.OfType<int>().Distinct()];
    }

    // Explorer лежит прямо в C:\Windows и сюда не попадает: запущенное из него запустил человек.
    private static bool IsHand(string path) => TheftSignsReader.IsRunner(path)
        || Signatures.InWindows(path) && (path.Contains(@"\System32\", StringComparison.OrdinalIgnoreCase) || path.Contains(@"\SysWOW64\", StringComparison.OrdinalIgnoreCase));

    internal static string? PathOf(int pid)
    {
        using var process = Processes.Open(pid, Native.ProcessQueryLimited);
        return process.IsInvalid ? null : Processes.ImagePath(process);
    }
}
