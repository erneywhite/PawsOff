using System.Diagnostics;
using System.Runtime.InteropServices;
using PawsOff.Core;
using PawsOff.Setup;

namespace PawsOff.App.Backend;

/// <summary>
/// Выйти из программ под охраной на время обновления и запустить их снова. Просим так же, как Windows при выключении:
/// браузер тогда запоминает вкладки, а программы из трея выходят совсем, а не прячутся.
/// </summary>
public sealed class ProgramExit(IReadOnlyList<OpenProgram> open)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);
    private readonly List<(string Name, string Exe, string Arguments)> _closed = [];

    /// <summary>OBS сами не выключаем: вдруг идёт эфир.</summary>
    public static bool IsLeftToHuman(OpenProgram program) => program.Kind == ProgramKind.Streaming || IsElsewhere(program);

    /// <summary>Открыта у другого человека, который тоже вошёл в Windows: окон его мы не видим, и сохранить он не успеет.</summary>
    public static bool IsElsewhere(OpenProgram program) => program.Pids.Any(pid => SessionOf(pid) is { } session && session != Session);

    private static readonly int? Session = SessionOf(Environment.ProcessId);

    private static int? SessionOf(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.SessionId;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null; // уже закрылась
        }
    }

    /// <summary>Браузер на Chromium или Discord, у которого не осталось окон.</summary>
    public static bool IsHidden(OpenProgram program)
    {
        var mine = program.Pids.Where(pid => SessionOf(pid) == Session).ToArray();
        // Firefox без окон не живёт: он в это время дописывает вкладки и вот-вот выйдет.
        return mine.Length > 0 && HidesInBackground(program) && !HasWindow(mine)
            && mine.Any(pid => ProgramRestart.CommandLineOf(pid)?.Contains(" --type=", StringComparison.Ordinal) == true);
    }

    /// <summary>Закрыть программу, которая осталась работать без окон.</summary>
    /// <param name="look">Что запущено сейчас.</param>
    /// <returns>Чем запустить её снова; null, если у неё появилось окно или она не вышла.</returns>
    public static Action? CloseHidden(Func<OpenProgram> look)
    {
        // Окно могли закрыть только что, и программа ещё дописывает своё: даём ей выйти самой.
        for (var clock = Stopwatch.StartNew(); clock.Elapsed < TimeSpan.FromSeconds(3); Thread.Sleep(250))
        {
            if (look().Pids.Count == 0)
                return () => { };
        }

        var program = look();
        if (!IsHidden(program))
            return null;
        program = program with { Pids = [.. program.Pids.Where(pid => SessionOf(pid) == Session)] };
        var main = Oldest(program.Pids);
        if (ProgramRestart.PathOf(main) is not { } exe)
            return null;
        var arguments = ReturnArguments(program, ProgramRestart.CommandLineOf(main), shown: false);
        return WaitForExit(program, shown: false, CancellationToken.None) ? () => UserLaunch.Start(exe, arguments) : null;
    }

    /// <summary>Кого удалось запустить снова.</summary>
    public IReadOnlyList<string> Restarted { get; private set; } = [];

    public void Quit(SetupContext context)
    {
        context.OnFail("программы", Restart);
        Quit(context, open);
    }

    public void Quit(SetupContext context, IReadOnlyList<OpenProgram> programs)
    {
        foreach (var program in programs)
        {
            var main = Oldest(program.Pids);
            if (ProgramRestart.PathOf(main) is not { } exe)
                continue; // уже вышла
            var shown = HasWindow([.. program.Pids]);
            var arguments = ReturnArguments(program, ProgramRestart.CommandLineOf(main), shown);
            if (IsLeftToHuman(program))
                throw new SetupException(SetupProblem.ProgramOpen, program.Name);
            context.Log($"прошу выйти: {program.Name}, процессов {program.Pids.Count}");
            // Без окон браузер на просьбу не отвечает, и Windows ждала бы его полминуты.
            if (shown || !HidesInBackground(program))
                Ask(program, exe);
            if (!WaitForExit(program, shown, context.Stop))
                throw new SetupException(SetupProblem.ProgramOpen, program.Name);
            _closed.Add((program.Name, exe, arguments));
        }
    }

    public void Restart() => Restarted = [.. _closed.DistinctBy(p => p.Exe, StringComparer.OrdinalIgnoreCase).Where(p => UserLaunch.Start(p.Exe, p.Arguments)).Select(p => p.Name)];

    /// <summary>С чем запустить снова, чтобы всё вернулось как было.</summary>
    /// <param name="shown">Было ли у программы окно. Из фона возвращаем в фон.</param>
    public static string ReturnArguments(OpenProgram program, string? line, bool shown) => program.Kind switch
    {
        ProgramKind.Telegram => line is null ? "" : ProgramRestart.Tail(line),
        ProgramKind.Browser when !IsFirefox(line) => shown ? "--restore-last-session" : "--no-startup-window",
        ProgramKind.Discord when !shown => "--start-minimized",
        _ when program.Id == "steam" => "-silent",
        _ => "",
    };

    // У Chromium процессы вкладок запущены с --type, у Firefox с -contentproc, а главный процесс у них без таких ключей.
    private static bool IsFirefox(string? line) => line?.Contains("firefox", StringComparison.OrdinalIgnoreCase) == true;

    // Остальных запустил он, значит, он самый старый.
    private static int Oldest(IReadOnlyList<int> pids) => pids.MinBy(pid => Ipc.ProcessClock.Of(pid) ?? DateTimeOffset.MaxValue);

    private static void Ask(OpenProgram program, string exe)
    {
        if (program.Kind == ProgramKind.Telegram)
            UserLaunch.Start(exe, $"{ReturnArguments(program, ProgramRestart.CommandLineOf(Oldest(program.Pids)), true)} -quit".Trim());
        else if (program.Id == "steam")
            UserLaunch.Start(exe, "-shutdown");
        else
            // Только главный: из-за дочерних без окон Windows отказала бы всем сразу.
            RestartManager.Shutdown([Oldest(program.Pids)]);
    }

    // Остаются в фоне без единого окна: сохранять там нечего.
    private static bool HidesInBackground(OpenProgram program) => program.Kind is ProgramKind.Browser or ProgramKind.Discord;

    private static bool WaitForExit(OpenProgram program, bool shown, CancellationToken stop)
    {
        // После закрытия окон браузер ещё дописывает вкладки. Если окон не было, дописывать нечего.
        var alone = shown ? Patience / 2 : TimeSpan.Zero;
        for (var clock = Stopwatch.StartNew(); ; stop.ThrowIfCancellationRequested())
        {
            var left = program.Pids.Where(pid => ProgramRestart.PathOf(pid) is not null).ToArray();
            if (left.Length == 0)
                return true;
            if (clock.Elapsed > alone && HidesInBackground(program) && !HasWindow(left))
            {
                foreach (var pid in left)
                    Kill(pid);
            }

            if (clock.Elapsed > Patience)
                return false;
            Thread.Sleep(200);
        }
    }

    private static void Kill(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            process.Kill();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private static bool HasWindow(int[] pids)
    {
        var found = false;
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out var pid);
            found |= pids.Contains(pid) && IsWindowVisible(window) && GetWindowTextLength(window) > 0;
            return !found;
        }, IntPtr.Zero);
        return found;
    }

    private delegate bool Each(IntPtr window, IntPtr state);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(Each each, IntPtr state);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll", EntryPoint = "GetWindowTextLengthW")]
    private static extern int GetWindowTextLength(IntPtr window);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
}
