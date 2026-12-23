// Что загружено внутри программы и как остановить чужую.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

// Файлы, отображённые в процесс как код. Список берём у ядра (VirtualQueryEx), а не из PEB: его процесс может подделать.
static class Modules
{
    // Причина отказа или null. seen: уже проверенные модули этого процесса.
    // Не видит код, который записан в память без файла.
    public static string Check(int pid, HashSet<string> seen, List<string> report = null)
    {
        IntPtr h = OpenProcess(0x410, false, pid); if (h == IntPtr.Zero) return "загруженные модули не проверить";
        try
        {
            IntPtr last = IntPtr.Zero; MBI m; long at = 0; var name = new StringBuilder(2048);
            while (VirtualQueryEx(h, new IntPtr(at), out m, new IntPtr(Marshal.SizeOf(typeof(MBI)))) != IntPtr.Zero)
            {
                at = m.Base.ToInt64() + m.Size.ToInt64(); if (m.Type != 0x1000000 || m.Alloc == last) continue; last = m.Alloc;
                name.Length = 0; if (GetMappedFileName(h, m.Alloc, name, name.Capacity) == 0) return "модуль без файла";
                string dev = name.ToString(); if (!seen.Add(m.Alloc + dev)) continue;
                string bad = CheckFile(@"\\?\GLOBALROOT" + dev, report); if (bad != null && !IsMain(pid, bad)) { seen.Remove(m.Alloc + dev); return "чужой модуль: " + bad; }
            }
            return null;
        }
        finally { CloseHandle(h); }
    }
    static bool IsMain(int pid, string path) { return string.Equals(Guard.ExePath(pid), path, StringComparison.OrdinalIgnoreCase); } // сам exe проверяет AppRule

    // Опасен файл без подписи в месте, куда пользователь может писать без прав администратора.
    static string CheckFile(string path, List<string> report)
    {
        IntPtr f = CreateFile(path, 0x80000000, 5, IntPtr.Zero, 3, 0, IntPtr.Zero); if (f == new IntPtr(-1)) return path + " (не открылся, " + Marshal.GetLastWin32Error() + ")";
        try
        {
            var b = new StringBuilder(2048); GetFinalPathNameByHandle(f, b, b.Capacity, 0); string p = b.ToString().Replace(@"\\?\", "");
            bool w = UserWritable(p); if (!w && report == null) return null; if (!w && p.StartsWith(@"C:\Windows\", StringComparison.OrdinalIgnoreCase)) return null;
            string org; uint r = AppRule.Signature(f, p, out org); if (report != null) report.Add((w ? "доступен на запись, " : "защищён правами, ") + (r == 0 ? org : "без подписи") + ", " + p);
            return w && r != 0 ? p : null;
        }
        finally { CloseHandle(f); }
    }

    // shortcut: смотрим файл и его папку, но не то, можно ли переименовать папки выше. При выключенном UAC пользователь
    // пишет почти везде, правило станет строже, проверить на ложные отказы до выпуска.
    public static bool UserWritable(string path)
    {
        IntPtr user; if (!WTSQueryUserToken(WTSGetActiveConsoleSessionId(), out user)) return true;
        try { using (WindowsIdentity.Impersonate(user)) return CanOpen(Path.GetDirectoryName(path), 2) || CanOpen(path, 0x40000) || CanOpen(path, 0x10000); }
        finally { CloseHandle(user); }
    }
    static bool CanOpen(string p, uint access) { IntPtr h = CreateFile(p, access, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero); if (h == new IntPtr(-1)) return false; CloseHandle(h); return true; }

    [StructLayout(LayoutKind.Sequential)] struct MBI { public IntPtr Base, Alloc; public int AllocProtect, Part; public IntPtr Size; public int State, Protect, Type, Pad; }
    [DllImport("kernel32")] static extern IntPtr VirtualQueryEx(IntPtr p, IntPtr a, out MBI m, IntPtr n);
    [DllImport("psapi", CharSet = CharSet.Unicode)] static extern int GetMappedFileName(IntPtr p, IntPtr a, StringBuilder b, int n);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern int GetFinalPathNameByHandle(IntPtr h, StringBuilder b, int n, int f);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr CreateFile(string p, uint a, uint s, IntPtr sa, uint d, uint f, IntPtr t);
    [DllImport("wtsapi32", SetLastError = true)] static extern bool WTSQueryUserToken(int s, out IntPtr t);
    [DllImport("kernel32")] static extern int WTSGetActiveConsoleSessionId();
    [DllImport("kernel32")] static extern IntPtr OpenProcess(int a, bool i, int pid);
    [DllImport("kernel32")] static extern bool CloseHandle(IntPtr h);
}

// Один процесс, один случай: сколько бы файлов он ни пробовал.
sealed class Incident
{
    public int Pid, Count; public string Key, Exe, Why, Publisher, Family; public DateTime First = DateTime.Now, Last; public bool Frozen; public List<int> Tree = new List<int>();
    public readonly List<string> Files = new List<string>();
    public override string ToString()
    {
        return First.ToString("HH:mm:ss.fff") + " " + Exe + " pid " + Pid + ", " + (Publisher ?? "без подписи") + ", " + Why + ", попыток " + Count + ", файлы: " + string.Join(" ", Files.Take(3)) + (Files.Count > 3 ? " и ещё " + (Files.Count - 3) : "")
            + ", запустили: " + Family + (Frozen ? ", заморожено процессов: " + Tree.Count : "");
    }
}

sealed class Incidents
{
    readonly bool freeze; readonly Dictionary<string, Incident> all = new Dictionary<string, Incident>();
    public Incidents(bool freezeStrangers) { freeze = freezeStrangers; }

    // Вызывается внутри запроса чужого процесса: пока не вернёмся, он ждёт ответа и об отказе не знает.
    public void Denied(int pid, string exe, string why, string file)
    {
        string key; try { key = pid + ":" + Process.GetProcessById(pid).StartTime.Ticks; } catch { key = pid + ":?"; }
        lock (all)
        {
            Incident i;
            if (!all.TryGetValue(key, out i))
            {
                all[key] = i = new Incident { Key = key, Pid = pid, Exe = exe, Why = why, Family = Family(pid) };
                string org = null; bool signed = exe != "?" && SignedBy(exe, out org); i.Publisher = signed ? org : null;
                // Морозим новое и подозрительное: без подписи и из места, куда пишет пользователь. Остальным хватает отказа.
                // shortcut: возраст программы и её хеш ещё не учитываем.
                if (freeze && !released.Contains(key) && why == "чужая программа" && !signed && exe != "?" && Modules.UserWritable(exe)) { i.Tree = Freeze(pid); i.Frozen = i.Tree.Count > 0; }
            }
            i.Count++; i.Last = DateTime.Now; if (!i.Files.Contains(file)) i.Files.Add(file);
        }
    }
    // «Отпустить без доступа»: дальше только отказы, повторно этот процесс не морозим.
    readonly HashSet<string> released = new HashSet<string>();
    public void Release(Incident i) { lock (all) released.Add(i.Key); Resume(i.Tree); }
    public List<Incident> Quiet(double seconds)
    {
        lock (all) { var done = all.Where(x => (DateTime.Now - x.Value.Last).TotalSeconds >= seconds).ToList(); foreach (var d in done) all.Remove(d.Key); return done.Select(x => x.Value).ToList(); }
    }

    static bool SignedBy(string exe, out string org)
    {
        org = null; try { string d = AppRule.Describe(exe); if (!d.StartsWith("0x0 ")) return false; org = d.Substring(4); return true; } catch { return false; }
    }

    // Процесс вместе с потомками. Повторяем, пока список растёт: потомок мог родиться во время обхода.
    static List<int> Freeze(int root)
    {
        var done = new List<int>();
        for (int round = 0; round < 5; round++)
        {
            var tree = new List<int> { root }; var snap = Snapshot();
            for (int k = 0; k < tree.Count; k++) foreach (var p in snap) if (p.Value.Key == tree[k] && !tree.Contains(p.Key) && StartedAfter(p.Key, tree[k])) tree.Add(p.Key);
            var fresh = tree.Except(done).ToList(); if (fresh.Count == 0) break;
            foreach (int pid in fresh) if (Suspend(pid)) done.Add(pid); else if (pid == root) return done; else tree.Remove(pid);
        }
        return done;
    }
    // Номер родителя мог достаться другому процессу: настоящий потомок всегда моложе.
    static bool StartedAfter(int child, int parent) { try { return Process.GetProcessById(child).StartTime >= Process.GetProcessById(parent).StartTime; } catch { return false; } }
    static bool Suspend(int pid) { IntPtr h = OpenProcess(0x800, false, pid); if (h == IntPtr.Zero) return false; try { return NtSuspendProcess(h) == 0; } finally { CloseHandle(h); } }
    static void Resume(IEnumerable<int> tree) { foreach (int pid in tree) { IntPtr h = OpenProcess(0x800, false, pid); if (h == IntPtr.Zero) continue; NtResumeProcess(h); CloseHandle(h); } }

    static string Family(int pid)
    {
        var snap = Snapshot(); var names = new List<string>(); int cur = pid;
        for (int k = 0; k < 5; k++) { KeyValuePair<int, string> p, up; if (!snap.TryGetValue(cur, out p) || !snap.TryGetValue(p.Key, out up) || p.Key == 0 || !StartedAfter(cur, p.Key)) break; names.Add(up.Value); cur = p.Key; }
        return names.Count == 0 ? "неизвестно" : string.Join(" <- ", names);
    }
    static Dictionary<int, KeyValuePair<int, string>> Snapshot()
    {
        var r = new Dictionary<int, KeyValuePair<int, string>>(); IntPtr s = CreateToolhelp32Snapshot(2, 0); var e = new ENTRY(); e.size = Marshal.SizeOf(e);
        for (bool ok = Process32First(s, ref e); ok; ok = Process32Next(s, ref e)) r[e.pid] = new KeyValuePair<int, string>(e.parent, e.exe);
        CloseHandle(s); return r;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct ENTRY { public int size, usage, pid; public IntPtr heap; public int module, threads, parent, pri, flags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string exe; }
    [DllImport("kernel32")] static extern IntPtr CreateToolhelp32Snapshot(int f, int pid);
    [DllImport("kernel32", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")] static extern bool Process32First(IntPtr s, ref ENTRY e);
    [DllImport("kernel32", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")] static extern bool Process32Next(IntPtr s, ref ENTRY e);
    [DllImport("ntdll")] static extern int NtSuspendProcess(IntPtr h);
    [DllImport("ntdll")] static extern int NtResumeProcess(IntPtr h);
    [DllImport("kernel32")] static extern IntPtr OpenProcess(int a, bool i, int pid);
    [DllImport("kernel32")] static extern bool CloseHandle(IntPtr h);
}

static partial class Guard
{
    static void TgModules()
    {
        name = "modules"; foreach (Process p in Process.GetProcessesByName("Telegram"))
        {
            var seen = new HashSet<string>(); var list = new List<string>(); var w = Stopwatch.StartNew(); string r = Modules.Check(p.Id, seen, list); long first = w.ElapsedMilliseconds;
            w.Restart(); for (int i = 0; i < 20; i++) Modules.Check(p.Id, seen); Log("итог: " + (r ?? "чужих нет") + ", модулей " + seen.Count + ", первый раз " + first + " мс, повтор " + w.ElapsedMilliseconds / 20.0 + " мс");
            foreach (string s in list) Log("  " + s);
        }
    }

    // Проверки на своих программах: чужая DLL и заморозка.
    static void Strangers()
    {
        name = "run"; Directory.CreateDirectory(Out); foreach (string f in Directory.GetFiles(Out, "*.txt")) if (Path.GetFileName(f) != "serve.txt") File.Delete(f);
        string sid, dir; IntPtr user = UserToken(out sid, out dir); if (Directory.Exists(Real)) Directory.Delete(Real, true);
        var only = new System.Security.AccessControl.DirectorySecurity(); only.SetSecurityDescriptorSddlForm("O:SYG:SYD:P(A;OICI;FA;;;SY)"); Directory.CreateDirectory(Real, only);
        for (int i = 0; i < 40; i++) File.WriteAllText(Real + @"\f" + i + ".txt", Marker); File.Copy(Self, Good, true); File.Copy(Self, Root + @"\thief.exe", true);
        string mnt = Mnt + @"\strangers"; RemoveDirectory(mnt);
        var fs = new GuardedFs(Real, new AppRule(Good, null) { CheckModules = true }, sid) { Incidents = new Incidents(true) }; Mounted = new Fsp.FileSystemHost(fs); Log("монтирование: 0x" + Mounted.Mount(mnt, null, false, 0).ToString("X"));

        foreach (string kind in new[] { "clean", "signed", "evil", "late" }) Wait(Launch(user, Good, "dll-host " + kind), 8000);

        int pid = Launch(user, Root + @"\thief.exe", "frozen-thief"); System.Threading.Thread.Sleep(4000);
        long a = new FileInfo(Out + @"\ticks-parent.txt").Length, b = new FileInfo(Out + @"\ticks-child.txt").Length; System.Threading.Thread.Sleep(1500);
        Log("за 1,5 с после заморозки прибавилось: родитель " + (new FileInfo(Out + @"\ticks-parent.txt").Length - a) + ", потомок " + (new FileInfo(Out + @"\ticks-child.txt").Length - b));
        Log("вор успел узнать об отказе: " + File.Exists(Out + @"\frozen-thief.txt"));
        var seen = fs.Incidents.Quiet(0); foreach (var i in seen) Log("  " + i);
        var cold = seen.FirstOrDefault(i => i.Pid == pid); if (cold != null) { fs.Incidents.Release(cold); System.Threading.Thread.Sleep(1500); Log("после «отпустить» родитель ожил: " + (new FileInfo(Out + @"\ticks-parent.txt").Length > a) + ", прочитал: " + (File.Exists(Out + @"\frozen-thief.txt") ? File.ReadAllText(Out + @"\frozen-thief.txt").Trim() : "нет записи")); }
        foreach (var p in Process.GetProcessesByName("thief")) p.Kill();
        foreach (var i in fs.Incidents.Quiet(0)) Log("  " + i);
        Mounted.Unmount(); Log("DONE");
    }

    static void DllHost(string kind)
    {
        name = "dll-" + kind; string f = Mnt + @"\strangers\f1.txt"; string signed = Out + @"\signed.dll";
        if (kind == "late") { Try("чтение до загрузки", () => File.ReadAllText(f).Length + " символов"); System.Threading.Thread.Sleep(400); }
        if (kind == "signed") { File.Copy(@"C:\Program Files (x86)\WinFsp\bin\winfsp-x64.dll", signed, true); Log("DLL загружена: " + (LoadLibrary(signed) != IntPtr.Zero)); }
        if (kind == "evil" || kind == "late") Log("DLL загружена: " + (LoadLibrary(Root + @"\evil.dll") != IntPtr.Zero));
        Try("чтение", () => File.ReadAllText(f).Length + " символов");
    }
    static void FrozenThief()
    {
        name = "frozen-thief"; Process.Start(new ProcessStartInfo(Self, "ticker child") { UseShellExecute = false }); new System.Threading.Thread(() => Ticker("parent")) { IsBackground = true }.Start(); System.Threading.Thread.Sleep(700);
        int ok = 0; for (int i = 0; i < 40; i++) try { File.ReadAllText(Mnt + @"\strangers\f" + i + ".txt"); ok++; } catch { }
        Log("прочитано " + ok + " из 40"); System.Threading.Thread.Sleep(8000);
    }
    static void Ticker(string who) { while (true) { File.AppendAllText(Out + @"\ticks-" + who + ".txt", "."); System.Threading.Thread.Sleep(50); } }
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern IntPtr LoadLibrary(string p);
}
