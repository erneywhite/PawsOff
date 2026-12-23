// Настоящий Telegram Desktop в сейфе. Только для виртуальной машины без входа в аккаунт.
// Содержимое tdata никуда не сохраняется: вор только считает, сколько файлов смог прочитать.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

static partial class SafeProbe
{
    static void Telegram()
    {
        name = "run"; Directory.CreateDirectory(Out);
        foreach (string f in Directory.GetFiles(Out)) File.Delete(f);
        bool was; foreach (int priv in new[] { 3, 5, 7, 18, 32 }) RtlAdjustPrivilege(priv, true, false, out was);
        IntPtr user;
        if (!WTSQueryUserToken(WTSGetActiveConsoleSessionId(), out user)) throw new Exception("WTSQueryUserToken " + Marshal.GetLastWin32Error());
        string profile; using (var id = new System.Security.Principal.WindowsIdentity(user))
            profile = (string)Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + id.User.Value, "ProfileImagePath", null);
        string dir = profile + @"\AppData\Roaming\Telegram Desktop", data = dir + @"\tdata", exe = dir + @"\Telegram.exe";
        foreach (Process p in Process.GetProcessesByName("Telegram")) { p.Kill(); p.WaitForExit(5000); }

        // Контроль: до защиты вор читает всё.
        LabelTree(dir, "S:(ML;OICI;NW;;;S-1-16-8192)", "S:(ML;;NW;;;S-1-16-8192)");
        FileList(data); Wait(Launch(user, 0x2000, "thief before \"" + dir + "\" 0"), 15000);

        string l = "S-1-16-" + 0x3100;
        LabelTree(dir, "S:(ML;OICI;NW;;;" + l + ")", "S:(ML;;NW;;;" + l + ")");
        LabelTree(data, "S:(ML;OICI;NWNR;;;" + l + ")", "S:(ML;;NWNR;;;" + l + ")");
        IntPtr hold = CreateFile(data, 1, 3, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        Log("папка удержана: " + (hold != new IntPtr(-1)));
        int pid = Launch(user, 0x3100, "parent", exe, true);
        IntPtr main = OpenProcess(0x1000, false, pid);
        Thread.Sleep(8000);
        Telegrams("через 8 с");
        int code; GetExitCodeProcess(main, out code);
        if (code != 259) { Log("Telegram закрылся, код 0x" + code.ToString("X") + ", проверка процесса недействительна"); Log("DONE"); return; }
        Wait(Launch(user, 0x2000, "shot start"), 8000);

        // Файлы, которые Telegram создал уже после установки меток, тоже должны быть закрыты.
        FileList(data);
        Wait(Launch(user, 0x2000, "thief after \"" + dir + "\" " + pid), 15000);
        Wait(Launch(user, 0x3000, "thief admin \"" + dir + "\" " + pid), 15000);

        // Ссылка tg:// из обычной программы.
        Launch(user, 0x2000, "open tg://resolve?domain=telegram");
        Thread.Sleep(6000);
        Telegrams("после tg://");
        Wait(Launch(user, 0x2000, "shot link"), 8000);
        GetExitCodeProcess(main, out code); Log("основной Telegram: " + (code == 259 ? "работает" : "закрылся, код 0x" + code.ToString("X")));
        Log("DONE");
        // Держим папку, пока жив Telegram, чтобы его можно было потрогать руками.
        try { Process.GetProcessById(pid).WaitForExit(); } catch { }
        CloseHandle(hold);
    }

    // Ручная проверка с аккаунтом: Telegram стартует в сейфе, перезапуск ярлыком на рабочем столе.
    // Метка account.flag навсегда отключает снимки экрана в этой ВМ.
    static void TelegramHold()
    {
        name = "run"; Directory.CreateDirectory(Out);
        foreach (string f in Directory.GetFiles(Out)) File.Delete(f);
        File.WriteAllText(AccountFlag, "");
        bool was; foreach (int priv in new[] { 3, 5, 7, 18, 32 }) RtlAdjustPrivilege(priv, true, false, out was);
        IntPtr user; if (!WTSQueryUserToken(WTSGetActiveConsoleSessionId(), out user)) throw new Exception("WTSQueryUserToken " + Marshal.GetLastWin32Error());
        string profile; using (var id = new System.Security.Principal.WindowsIdentity(user))
            profile = (string)Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + id.User.Value, "ProfileImagePath", null);
        string dir = profile + @"\AppData\Roaming\Telegram Desktop", exe = dir + @"\Telegram.exe", l = "S-1-16-" + 0x3100;
        // -quit просит запущенный Telegram закрыться самому.
        foreach (Process p in Process.GetProcessesByName("Telegram")) { Launch(user, 0x3100, "-quit", exe, true); if (!p.WaitForExit(10000)) throw new Exception("Telegram не закрылся по -quit"); }
        string package = dir + @"\tupdates\ready-package";
        IntPtr hold = CreateFile(dir + @"\tdata", 1, 3, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero); Log("папка удержана: " + (hold != new IntPtr(-1)));
        File.WriteAllText(StartFlag, "");
        IntPtr main = IntPtr.Zero; bool first = true;
        while (true)
        {
            int code;
            if (main != IntPtr.Zero && GetExitCodeProcess(main, out code) && code != 259)
            {
                Log(DateTime.Now.ToString("HH:mm:ss") + " Telegram закрылся, код 0x" + code.ToString("X") + ", пакет обновления: " + (File.Exists(package) ? "есть" : "нет")); CloseHandle(main); main = IntPtr.Zero;
            }
            if (File.Exists(StartFlag))
            {
                File.Delete(StartFlag);
                if (main == IntPtr.Zero)
                {
                    LabelTree(dir, "S:(ML;OICI;NW;;;" + l + ")", "S:(ML;;NW;;;" + l + ")");
                    LabelTree(dir + @"\tdata", "S:(ML;OICI;NWNR;;;" + l + ")", "S:(ML;;NWNR;;;" + l + ")");
                    Log(DateTime.Now.ToString("HH:mm:ss") + " запуск, версия " + FileVersionInfo.GetVersionInfo(exe).ProductVersion);
                    if (File.Exists(package))
                    {
                        // Пакет лежит в папке с меткой, подменить его снизу нельзя. Один запуск без запрета, чтобы сработал Updater.exe.
                        Log("  есть обновление, запускаю без запрета дочерних процессов"); Launch(user, 0x3100, "parent", exe, false);
                        for (int i = 0; i < 20; i++)
                        {
                            Thread.Sleep(1000);
                            string s = ""; foreach (string n in new[] { "Telegram", "Updater" }) foreach (Process p in Process.GetProcessesByName(n)) s += " " + n + "(" + p.Id + ") " + Level(p.Id);
                            Log("  " + i + " с:" + s);
                        }
                        Log("  версия " + FileVersionInfo.GetVersionInfo(exe).ProductVersion + ", пакет: " + File.Exists(package));
                        foreach (Process p in Process.GetProcessesByName("Telegram")) { Launch(user, 0x3100, "-quit", exe, true); p.WaitForExit(10000); }
                    }
                    main = OpenProcess(0x1000, false, Launch(user, 0x3100, "parent", exe, true));
                }
                else { Log(DateTime.Now.ToString("HH:mm:ss") + " уже запущен, показываю окно"); Launch(user, 0x3100, "parent", exe, true); }
                Thread.Sleep(5000); Telegrams("после запуска");
                if (first) { Log("DONE"); first = false; }
            }
            if (File.Exists(SendFlag))
            {
                File.Delete(SendFlag);
                // shortcut: путь зашит, пока это проба. В службе путь придёт от окошка-приёмника и его надо проверять.
                if (main == IntPtr.Zero) Log("передача файла: Telegram не запущен");
                else
                {
                    int s = Launch(user, 0x3100, "-sendpath \"" + SendFile + "\"", exe, true);
                    Thread.Sleep(4000); Telegrams("после передачи файла (вторая копия была pid " + s + ")");
                    Log("SENT");
                }
            }
            Thread.Sleep(300);
        }
    }
    const string SendFlag = Root + @"\send.flag", SendFile = Root + @"\paws-off-test.txt";
    const string StartFlag = Root + @"\start.flag", AccountFlag = Root + @"\account.flag";

    // Перебор: какой уровень и какой запрет переживает Telegram.
    static void TelegramMatrix()
    {
        name = "run"; Directory.CreateDirectory(Out);
        foreach (string f in Directory.GetFiles(Out)) File.Delete(f);
        bool was; foreach (int priv in new[] { 3, 5, 7, 18, 32 }) RtlAdjustPrivilege(priv, true, false, out was);
        IntPtr user; if (!WTSQueryUserToken(WTSGetActiveConsoleSessionId(), out user)) throw new Exception("WTSQueryUserToken");
        string profile; using (var id = new System.Security.Principal.WindowsIdentity(user))
            profile = (string)Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + id.User.Value, "ProfileImagePath", null);
        string dir = profile + @"\AppData\Roaming\Telegram Desktop", l = "S-1-16-" + 0x3100;
        LabelTree(dir, "S:(ML;OICI;NW;;;" + l + ")", "S:(ML;;NW;;;" + l + ")");
        LabelTree(dir + @"\tdata", "S:(ML;OICI;NWNR;;;" + l + ")", "S:(ML;;NWNR;;;" + l + ")");
        foreach (bool restrict in new[] { false, true })
        {
            foreach (Process p in Process.GetProcessesByName("Telegram")) { p.Kill(); p.WaitForExit(5000); }
            int pid = Launch(user, 0x3100, "parent", dir + @"\Telegram.exe", restrict);
            IntPtr h = OpenProcess(0x1000, false, pid);
            Thread.Sleep(8000);
            int code; GetExitCodeProcess(h, out code); CloseHandle(h);
            Log("запрет=" + restrict + " код=" + (code == 259 ? "работает" : "0x" + code.ToString("X")));
            Telegrams("запрет=" + restrict);
            Wait(Launch(user, 0x2000, "shot m" + (restrict ? 1 : 0)), 8000);
        }
        try { using (var fs = new FileStream(dir + @"\log.txt", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) using (var sr = new StreamReader(fs)) Log("log.txt:\n" + sr.ReadToEnd()); } catch (Exception e) { Log(e.Message); }
        Log("DONE");
    }
    [DllImport("kernel32", SetLastError = true)] static extern bool GetExitCodeProcess(IntPtr h, out int code);

    static void Wait(int pid, int ms) { try { if (!Process.GetProcessById(pid).WaitForExit(ms)) Log("pid " + pid + " не завершился"); } catch { } }

    static void Telegrams(string when)
    {
        Process[] all = Process.GetProcessesByName("Telegram");
        Log("Telegram " + when + ": процессов " + all.Length);
        foreach (Process p in all) Log("  pid=" + p.Id + " level=" + Level(p.Id) + " память=" + p.WorkingSet64 / 1048576 + " МБ");
    }

    static void LabelTree(string root, string dirLabel, string fileLabel)
    {
        Apply(root, dirLabel, 0x10);
        foreach (string d in Directory.GetDirectories(root, "*", SearchOption.AllDirectories)) Apply(d, dirLabel, 0x10);
        foreach (string f in Directory.GetFiles(root, "*", SearchOption.AllDirectories)) Apply(f, fileLabel, 0x10);
    }

    static void FileList(string data) { File.WriteAllLines(Out + @"\files.dat", Directory.GetFiles(data, "*", SearchOption.AllDirectories)); }

    static void Thief(string tag, string dir, int pid)
    {
        name = "thief-" + tag; Describe();
        string[] files = File.ReadAllLines(Out + @"\files.dat"); int ok = 0; var errors = new SortedDictionary<int, int>();
        foreach (string f in files)
        {
            IntPtr h = CreateFile(f, 0x80000000, 7, IntPtr.Zero, 3, 0, IntPtr.Zero); int e = Marshal.GetLastWin32Error();
            if (h != new IntPtr(-1)) { ok++; CloseHandle(h); if (tag != "before") Log("  ОТКРЫЛСЯ " + f.Substring(dir.Length)); }
            else { int n; errors.TryGetValue(e, out n); errors[e] = n + 1; }
        }
        string s = "tdata: открыто " + ok + " из " + files.Length; foreach (var k in errors) s += ", ошибка " + k.Key + ": " + k.Value;
        Log(s);
        try { Log("список tdata: " + Directory.GetFileSystemEntries(dir + @"\tdata").Length); } catch (Exception e) { Log("список tdata: " + e.GetType().Name); }
        IntPtr w = CreateFile(dir + @"\version.dll", 0x40000000, 0, IntPtr.Zero, 1, 0x04000000, IntPtr.Zero); // удаляется при закрытии
        Log("подложить DLL рядом с Telegram.exe: " + Res(Close(w)));
        Log("переписать Telegram.exe: " + Res(Close(CreateFile(dir + @"\Telegram.exe", 0x40000000, 7, IntPtr.Zero, 3, 0, IntPtr.Zero))));
        Log("переименовать папку Telegram: " + Res(MoveBack(dir, dir + "2")));
        if (pid != 0) Proc("Telegram", pid);
    }

    static void Shot(string tag)
    {
        if (File.Exists(AccountFlag)) return; // в ВМ чужая переписка, снимки запрещены
        SetProcessDPIAware();
        var b = System.Windows.Forms.SystemInformation.VirtualScreen;
        using (var bmp = new Bitmap(b.Width, b.Height)) { using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(b.Location, Point.Empty, b.Size); bmp.Save(Out + "\\" + tag + ".png"); }
    }
    [DllImport("user32")] static extern bool SetProcessDPIAware();
}
