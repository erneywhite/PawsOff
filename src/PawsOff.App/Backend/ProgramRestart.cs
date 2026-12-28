using System.Diagnostics;
using System.Runtime.InteropServices;
using PawsOff.Core;

namespace PawsOff.App.Backend;

/// <summary>Перезапуск программы, которая мешает закрыть её папку.</summary>
public interface IProgramRestart
{
    /// <summary>Умею ли я попросить эту программу выйти.</summary>
    bool Knows(ProgramCard card);

    /// <summary>Работает без единого окна: сам человек из неё уже не выйдет, выходить не из чего.</summary>
    bool IsHidden(ProgramCard card) => false;

    /// <summary>Попросить выйти и подождать. Силой завершает только ту, у которой не осталось окон: просить её не о чем.</summary>
    /// <returns>Чем запустить её снова; null, если она не вышла.</returns>
    Task<Action?> QuitAsync(ProgramCard card);
}

/// <summary>
/// Работает от имени человека: служба запустила бы программу от SYSTEM. Крестик окна не подходит, Telegram от
/// него прячется в трей, поэтому каждую программу просим так, как она сама это умеет.
/// </summary>
public sealed class ProgramRestart : IProgramRestart
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15), Look = TimeSpan.FromMilliseconds(250);

    // Второй экземпляр с этим ключом передаёт первому «выходи» и закрывается сам.
    private static string? QuitArgument(ProgramCard card) => card.Kind == ProgramKind.Telegram ? "-quit"
        : card.Id == "steam" ? "-shutdown" : null;

    public bool Knows(ProgramCard card) => QuitArgument(card) is not null && card.ExePath is not null || IsHidden(card);

    // Edge и Chrome после закрытия окон остаются в памяти, чтобы открываться быстрее, Discord прячется в трей.
    public bool IsHidden(ProgramCard card) => card.ExePath is { } exe && ProgramExit.IsHidden(Open(card, exe));

    private static OpenProgram Open(ProgramCard card, string exe) => new(card.Id, card.Name, card.Kind, Running(exe));

    public async Task<Action?> QuitAsync(ProgramCard card)
    {
        if (card.ExePath is not { } exe)
            return null;
        if (QuitArgument(card) is not { } quit)
            return await Task.Run(() => ProgramExit.CloseHidden(() => Open(card, exe)));
        var running = await Task.Run(() => Running(exe));
        if (running.Count == 0)
            return () => { };
        // Ключи те же, что были: с другой рабочей папкой это был бы другой Telegram.
        var arguments = Arguments(running[0]);
        if (!UserLaunch.Start(exe, $"{arguments} {quit}".Trim()))
            return null;
        for (var clock = Stopwatch.StartNew(); clock.Elapsed < Patience;)
        {
            await Task.Delay(Look);
            if ((await Task.Run(() => Running(exe))).Count == 0)
                return () => UserLaunch.Start(exe, arguments);
        }

        return null;
    }

    private static List<int> Running(string exe)
    {
        var found = new List<int>();
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
        {
            using (process)
            {
                if (string.Equals(PathOf(process.Id), exe, StringComparison.OrdinalIgnoreCase))
                    found.Add(process.Id);
            }
        }

        return found;
    }

    internal static string? PathOf(int pid)
    {
        using var handle = OpenProcess(QueryLimited, false, pid);
        var buffer = new char[32768];
        var size = buffer.Length;
        return !handle.IsInvalid && QueryFullProcessImageName(handle, 0, buffer, ref size) ? new string(buffer, 0, size) : null;
    }

    /// <summary>С чем программу запустили, без ссылки: открывать тот же чат второй раз не надо.</summary>
    private static string Arguments(int pid) => CommandLineOf(pid) is { } line ? Tail(line) : "";

    internal static string? CommandLineOf(int pid)
    {
        using var handle = OpenProcess(QueryLimited, false, pid);
        if (handle.IsInvalid)
            return null;
        var buffer = Marshal.AllocHGlobal(65536);
        try
        {
            // UNICODE_STRING: длина в байтах, а строка по указателю внутри того же буфера.
            if (NtQueryInformationProcess(handle, CommandLine, buffer, 65536, out _) != 0 || Marshal.ReadIntPtr(buffer, 8) is var text && text == IntPtr.Zero)
                return null;
            return Marshal.PtrToStringUni(text, (ushort)Marshal.ReadInt16(buffer) / 2);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>Командная строка без имени программы и без хвоста «-- tg://…».</summary>
    public static string Tail(string line)
    {
        line = line.TrimStart();
        var end = line.StartsWith('"') ? line.IndexOf('"', 1) + 1 : line.IndexOf(' ');
        if (end <= 0)
            return "";
        var rest = line[end..].Trim();
        return rest.Contains("tg:", StringComparison.OrdinalIgnoreCase) || rest.Contains("--") ? "" : rest;
    }

    private const int QueryLimited = 0x1000, CommandLine = 60;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeProcessHandle OpenProcess(int access, bool inherit, int pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
    private static extern bool QueryFullProcessImageName(Microsoft.Win32.SafeHandles.SafeProcessHandle process, int flags, [Out] char[] name, ref int size);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(Microsoft.Win32.SafeHandles.SafeProcessHandle process, int kind, IntPtr data, int size, out int needed);
}
