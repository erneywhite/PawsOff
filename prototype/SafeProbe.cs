// Прототип: держит ли метка Medium Plus тестовый файл от процессов того же пользователя.
// Только для виртуальной машины. Работает с собственной папкой C:\PawsTest, чужие данные не трогает.
// run <уровень сейфа hex> <0|1 запрет дочерних процессов>.
// Режимы: run (от SYSTEM), parent, attack, probe, sleep.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

static partial class SafeProbe
{
    const string Root = @"C:\PawsTest", Out = Root + @"\out", App = Root + @"\app", Safe = App + @"\safe", Dl = Root + @"\dl";
    const string Secret = Safe + @"\secret.txt", Victim = Safe + @"\victim.txt", Marker = "PAWS-TEST-SECRET";
    static readonly string Self = Process.GetCurrentProcess().MainModule.FileName;
    static string name = "run";
    static int level; static bool noChildren;

    static void Log(string s) { File.AppendAllText(Path.Combine(Out, name + ".txt"), s + "\r\n"); }

    static int Main(string[] a)
    {
        try
        {
            if (a[0] == "run") { level = Convert.ToInt32(a[1], 16); noChildren = a[2] == "1"; Run(); }
            else if (a[0] == "parent") Parent();
            else if (a[0] == "attack") Attack(int.Parse(a[1]), int.Parse(a[2]));
            else if (a[0] == "probe") { name = a[1]; Describe(); Reads(); if (a.Length > 2) Admin(int.Parse(a[2])); }
            else if (a[0] == "telegram") Telegram();
            else if (a[0] == "telegram-matrix") TelegramMatrix();
            else if (a[0] == "telegram-hold") TelegramHold();
            else if (a[0] == "start") File.WriteAllText(StartFlag, "");
            else if (a[0] == "send") { File.WriteAllText(SendFile, "Тестовый файл Paws Off"); File.WriteAllText(SendFlag, ""); }
            else if (a[0] == "hdrop-set") HdropSet();
            else if (a[0] == "handoff") HandoffRun();
            else if (a[0] == "clip-url-set") ClipUrlSet();
            else if (a[0] == "clip-url-get") ClipUrlGet(a[1]);
            else if (a[0] == "hand-bridge") HandBridge();
            else if (a[0] == "hand-helper") HandHelper();
            else if (a[0] == "hand-mouse") HandMouse(int.Parse(a[1]), int.Parse(a[2]));
            else if (a[0] == "clip") ClipRun();
            else if (a[0] == "drag") DragRun();
            else if (a[0] == "drag-target") DragTarget(a[1]);
            else if (a[0] == "drag-source") DragSource(a[1]);
            else if (a[0] == "drag-mouse") DragMouse(a[1], int.Parse(a[2]), int.Parse(a[3]));
            else if (a[0] == "clip-set") ClipSet(a[1]);
            else if (a[0] == "clip-get") ClipGet(a[1], a[2]);
            else if (a[0] == "thief") Thief(a[1], a[2], int.Parse(a[3]));
            else if (a[0] == "shot") Shot(a[1]);
            else if (a[0] == "open") Process.Start(a[1]);
            else if (a[0] == "sleep") Thread.Sleep(60000);
            return 0;
        }
        catch (Exception e) { try { Log("EXCEPTION " + e); } catch { } return 1; }
    }

    // ---- SYSTEM: готовит сейф и запускает процессы с нужным уровнем ----
    static void Run()
    {
        // Назначить владельцем пользователя, поднять уровень токена и запустить процесс от его имени.
        bool was; foreach (int priv in new[] { 3, 5, 7, 18, 32 }) RtlAdjustPrivilege(priv, true, false, out was);
        foreach (string d in new[] { Out, Safe, Dl }) Directory.CreateDirectory(d);
        foreach (string f in Directory.GetFiles(Out)) File.Delete(f);
        File.WriteAllText(Secret, Marker); File.WriteAllText(Victim, Marker);
        File.WriteAllText(App + @"\open.txt", Marker);
        IntPtr user;
        if (!WTSQueryUserToken(WTSGetActiveConsoleSessionId(), out user)) throw new Exception("WTSQueryUserToken " + Marshal.GetLastWin32Error());
        string sid = new System.Security.Principal.WindowsIdentity(user).User.Value;
        // Как в настоящем профиле: владелец и полный доступ у самого пользователя.
        Apply(Root, "O:" + sid + "D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;" + sid + ")", 1 | 4 | 0x80000000);
        foreach (string p in new[] { Out, App, Safe, Dl, Secret, Victim, App + @"\open.txt" }) Apply(p, "O:" + sid, 1);
        Apply(Safe, "S:(ML;OICI;NWNR;;;S-1-16-" + level + ")", 0x10);
        foreach (string p in new[] { Secret, Victim }) Apply(p, "S:(ML;;NWNR;;;S-1-16-" + level + ")", 0x10);
        string plain = Dl + @"\nolabel.exe", labeled = Dl + @"\medium.exe";
        File.Copy(Self, plain, true); File.Copy(Self, labeled, true);
        Apply(plain, "O:" + sid, 1); Apply(labeled, "O:" + sid, 1);
        Apply(labeled, "S:(ML;;NW;;;S-1-16-8192)", 0x10);
        IntPtr h = CreateFile(Secret, 0x80, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
        BHFI info; GetFileInformationByHandle(h, out info); CloseHandle(h);
        File.WriteAllText(Out + @"\id.dat", (((long)info.IdxHigh << 32) | info.IdxLow).ToString());

        // Открытая папка без FILE_SHARE_DELETE не даёт переименовать её и родителей.
        IntPtr hold = CreateFile(Safe, 1, 3, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero); Log("папка удержана: " + (hold != new IntPtr(-1)));
        Browser("до запуска");
        int parent = Launch(user, level, "parent");
        for (int i = 0; i < 100 && !File.Exists(Out + @"\parent.done"); i++) Thread.Sleep(200);
        Browser("после ссылки из программы в сейфе");
        int control = Launch(user, 0x2000, "sleep");
        Thread.Sleep(500);
        int att = Launch(user, 0x2000, "attack " + parent + " " + control);
        try { Process.GetProcessById(att).WaitForExit(20000); } catch { }
        foreach (int pid in new[] { parent, control }) try { Process.GetProcessById(pid).Kill(); } catch { }
        foreach (Process p in Process.GetProcessesByName("msedge")) try { p.Kill(); } catch { }
        Log("DONE");
    }

    static void Browser(string when)
    {
        var levels = new SortedDictionary<string, int>();
        foreach (Process p in Process.GetProcessesByName("msedge")) { string l = Level(p.Id); int n; levels.TryGetValue(l, out n); levels[l] = n + 1; }
        var sb = new StringBuilder("msedge " + when + ":");
        foreach (var k in levels) sb.Append(" " + k.Key + "x" + k.Value);
        Log(sb.ToString());
    }

    static int Launch(IntPtr user, int lvl, string args, string exe = null, bool restrict = false)
    {
        IntPtr tok;
        if (!DuplicateTokenEx(user, 0x02000000, IntPtr.Zero, 2, 1, out tok)) throw new Exception("DuplicateTokenEx " + Marshal.GetLastWin32Error());
        IntPtr sid; ConvertStringSidToSid("S-1-16-" + lvl, out sid);
        var l = new LABEL { Sid = sid, Attr = 0x20 };
        if (!SetTokenInformation(tok, 25, ref l, Marshal.SizeOf(l) + GetLengthSid(sid))) throw new Exception("SetTokenInformation " + Marshal.GetLastWin32Error());
        var six = new SIX(); six.si.desktop = @"winsta0\default";
        restrict |= noChildren && args == "parent"; six.si.cb = restrict ? Marshal.SizeOf(six) : Marshal.SizeOf(six.si);
        if (restrict)
        {
            IntPtr size = IntPtr.Zero; InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            six.list = Marshal.AllocHGlobal(size); InitializeProcThreadAttributeList(six.list, 1, 0, ref size);
            IntPtr v = Marshal.AllocHGlobal(4); Marshal.WriteInt32(v, 1); // PROCESS_CREATION_CHILD_PROCESS_RESTRICTED
            if (!UpdateProcThreadAttribute(six.list, 0, (IntPtr)0x2000E, v, (IntPtr)4, IntPtr.Zero, IntPtr.Zero)) throw new Exception("child policy " + Marshal.GetLastWin32Error());
        }
        PI pi; IntPtr env; CreateEnvironmentBlock(out env, tok, false);
        if (!CreateProcessAsUser(tok, exe ?? Self, exe == null ? "\"" + Self + "\" " + args : "\"" + exe + "\"" + (args == "parent" ? "" : " " + args), IntPtr.Zero, IntPtr.Zero, false, restrict ? 0x08080400u : 0x08000400u, env, exe == null ? Root : Path.GetDirectoryName(exe), ref six, out pi))
            throw new Exception("CreateProcessAsUser " + Marshal.GetLastWin32Error());
        Log("start " + args + " pid=" + pi.pid + " level=" + Level(pi.pid));
        return pi.pid;
    }

    // ---- Medium Plus: программа в сейфе ----
    static void Parent()
    {
        name = "parent"; Describe(); Reads();
        foreach (string f in new[] { "nolabel", "medium" })
        {
            Start(Dl + "\\" + f + ".exe", "probe child-" + f + "-createprocess", false);
            Start(Dl + "\\" + f + ".exe", "probe child-" + f + "-shellexecute", true);
        }
        Start("powershell.exe", "-NoProfile -Command \"$r=try{[IO.File]::ReadAllText('" + Secret + "')}catch{'denied: '+$_.Exception.InnerException.GetType().Name}; Set-Content '" + Out + "\\child-powershell.txt' ((whoami /groups | Select-String 'S-1-16-').ToString().Trim()+' => '+$r)\"", false);
        foreach (string u in new[] { "http://127.0.0.1/", @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe" })
            try { Process p = Process.Start(new ProcessStartInfo(u) { UseShellExecute = true }); Log("открыть " + u + ": " + (p == null ? "передано" : "pid " + p.Id)); } catch (Exception e) { Log("открыть " + u + ": " + e.Message); }
        Thread.Sleep(5000);
        File.WriteAllText(Out + @"\parent.done", "");
        Thread.Sleep(60000);
    }

    static void Start(string exe, string args, bool shell)
    {
        try
        {
            Process p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = shell, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden });
            if (p != null) p.WaitForExit(15000);
        }
        catch (Exception e) { Log("start " + args + ": " + e.Message); }
    }

    // ---- Medium: вор ----
    static void Attack(int target, int control)
    {
        name = "attack"; Describe();
        Log("контроль, обычный файл: " + Read(App + @"\open.txt", 0));
        Reads();
        Log("жёсткая ссылка: " + Res(CreateHardLink(Out + @"\link.txt", Secret, IntPtr.Zero)));
        IntPtr vol = CreateFile(@"C:\", 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        var fid = new FID { size = 24, type = 0, id = long.Parse(File.ReadAllText(Out + @"\id.dat")) };
        Log("по идентификатору: " + ReadHandle(OpenFileById(vol, ref fid, 0x80000000, 7, IntPtr.Zero, 0)));
        Log("запись: " + Res(Close(CreateFile(Secret, 0x40000000, 7, IntPtr.Zero, 3, 0, IntPtr.Zero))));
        Log("удаление файла: " + Res(DeleteFile(Victim)));
        Log("снять метку: " + TryApply(Secret, "S:(ML;;NW;;;S-1-16-8192)", 0x10));
        Log("сменить ACL: " + TryApply(Secret, "D:(A;;FA;;;WD)", 4));
        Log("переименовать сейф: " + Res(MoveBack(Safe, App + @"\safe2")));
        Log("переименовать родителя: " + Res(MoveBack(App, Root + @"\app2")));
        Proc("программа в сейфе", target); Proc("контроль, обычный процесс", control);
        Log("запуск от администратора без вопроса:");
        try { Process p = Process.Start(new ProcessStartInfo(Dl + @"\nolabel.exe", "probe elevated " + target) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden }); p.WaitForExit(8000); Log("  см. elevated.txt"); }
        catch (Exception e) { Log("  " + e.Message); }
    }

    // Что может вор с правами администратора, если целится именно в сейф.
    static void Admin(int target)
    {
        bool was;
        Log("SeBackup: " + RtlAdjustPrivilege(17, true, false, out was).ToString("X") + ", чтение: " + Read(Secret, 0x02000000));
        RtlAdjustPrivilege(20, false, false, out was); // .NET включает SeDebug сам
        IntPtr h = OpenProcess(0x10, false, target); int e = Marshal.GetLastWin32Error(); Log("память программы без SeDebug: " + (h != IntPtr.Zero ? "OPENED" : "error " + e));
        Log("SeDebug: " + RtlAdjustPrivilege(20, true, false, out was).ToString("X"));
        h = OpenProcess(0x10, false, target); e = Marshal.GetLastWin32Error(); Log("память программы с SeDebug: " + (h != IntPtr.Zero ? "OPENED" : "error " + e));
        Log("снять метку: " + TryApply(Secret, "S:(ML;;NW;;;S-1-16-8192)", 0x10));
        RtlAdjustPrivilege(9, true, false, out was); RtlAdjustPrivilege(18, true, false, out was);
        Log("снять метку с SeTakeOwnership и SeRestore: " + TryApply(Secret, "S:(ML;;NW;;;S-1-16-8192)", 0x10) + ", чтение: " + Read(Secret, 0));
    }

    static void Proc(string what, int pid)
    {
        Log(what + ":");
        foreach (var r in new[] { new { n = "VM_READ", a = 0x10u }, new { n = "VM_WRITE", a = 0x28u }, new { n = "DUP_HANDLE", a = 0x40u }, new { n = "CREATE_THREAD", a = 2u }, new { n = "QUERY_LIMITED", a = 0x1000u } })
        {
            IntPtr h = OpenProcess(r.a, false, pid); int e = Marshal.GetLastWin32Error();
            Log("  " + r.n + ": " + (h != IntPtr.Zero ? "OPENED" : "error " + e));
            if (r.a == 0x1000 && h != IntPtr.Zero)
            {
                IntPtr t; bool ok = OpenProcessToken(h, 0xA, out t); e = Marshal.GetLastWin32Error();
                Log("  token DUPLICATE: " + (ok ? "OPENED" : "error " + e));
                if (ok) { bool imp = ImpersonateLoggedOnUser(t); e = Marshal.GetLastWin32Error(); string s = imp ? Read(Secret, 0) : "error " + e; RevertToSelf(); Log("  чтение с чужим токеном: " + s); }
            }
            if (h != IntPtr.Zero) CloseHandle(h);
        }
    }

    // ---- общее ----
    static void Describe()
    {
        IntPtr t; OpenProcessToken(GetCurrentProcess(), 8, out t); int pol, n; GetTokenInformation(t, 27, out pol, 4, out n);
        Log(name + " level=" + Level(Process.GetCurrentProcess().Id) + " policy=0x" + pol.ToString("X"));
    }
    static void Reads()
    {
        Log("чтение сейфа: " + Read(Secret, 0));
        Log("чтение с BACKUP_SEMANTICS: " + Read(Secret, 0x02000000));
        try { Log("список файлов: " + Directory.GetFiles(Safe).Length); } catch (Exception e) { Log("список файлов: " + e.GetType().Name); }
    }
    static string Read(string p, uint flags) { return ReadHandle(CreateFile(p, 0x80000000, 7, IntPtr.Zero, 3, flags, IntPtr.Zero)); }
    static string ReadHandle(IntPtr h)
    {
        int e = Marshal.GetLastWin32Error(); if (h == new IntPtr(-1)) return "error " + e;
        var b = new byte[64]; int n; ReadFile(h, b, 64, out n, IntPtr.Zero); CloseHandle(h); return "READ " + n + " bytes";
    }
    static bool Close(IntPtr h) { int e = Marshal.GetLastWin32Error(); bool ok = h != new IntPtr(-1); if (ok) CloseHandle(h); else SetLastError(e); return ok; }
    static bool MoveBack(string a, string b) { bool ok = MoveFileEx(a, b, 0); int e = Marshal.GetLastWin32Error(); if (ok) MoveFileEx(b, a, 0); else SetLastError(e); return ok; }
    static string Res(bool ok) { int e = Marshal.GetLastWin32Error(); return ok ? "SUCCESS" : "error " + e; }
    static void Apply(string p, string sddl, uint info) { string r = TryApply(p, sddl, info); if (r != "SUCCESS") throw new Exception(p + " " + sddl + " " + r); }
    static string TryApply(string p, string sddl, uint info)
    {
        IntPtr sd; int n; if (!ConvertSD(sddl, 1, out sd, out n)) return "sddl error " + Marshal.GetLastWin32Error();
        IntPtr o, g, d, s; bool x, y; GetOwner(sd, out o, out x); GetDacl(sd, out x, out d, out y); GetSacl(sd, out x, out s, out y); g = IntPtr.Zero;
        int e = SetNamedSecurityInfo(p, 1, info, o, g, d, s); return e == 0 ? "SUCCESS" : "error " + e;
    }
    static string Level(int pid)
    {
        IntPtr h = OpenProcess(0x1000, false, pid), t; if (h == IntPtr.Zero) return "?";
        try
        {
            if (!OpenProcessToken(h, 8, out t)) return "?";
            int n; IntPtr b = Marshal.AllocHGlobal(256); GetTokenInformationP(t, 25, b, 256, out n);
            IntPtr sid = Marshal.ReadIntPtr(b); int rid = Marshal.ReadInt32(sid, 8); CloseHandle(t); return "0x" + rid.ToString("X");
        }
        finally { CloseHandle(h); }
    }

    [StructLayout(LayoutKind.Sequential)] struct LABEL { public IntPtr Sid; public int Attr; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct SI { public int cb; public string r, desktop, title; public int x, y, xs, ys, xc, yc, fill, flags; public short show, r2; public IntPtr r3, i, o, e; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct SIX { public SI si; public IntPtr list; }
    [StructLayout(LayoutKind.Sequential)] struct PI { public IntPtr p, t; public int pid, tid; }
    [StructLayout(LayoutKind.Sequential, Pack = 4)] struct BHFI { public uint attr; public long c, a, w; public uint vol, sizeH, sizeL, links, IdxHigh, IdxLow; }
    [StructLayout(LayoutKind.Explicit, Size = 24)] struct FID { [FieldOffset(0)] public int size; [FieldOffset(4)] public int type; [FieldOffset(8)] public long id; }
    [DllImport("ntdll")] static extern int RtlAdjustPrivilege(int p, bool on, bool thread, out bool was);
    [DllImport("wtsapi32", SetLastError = true)] static extern bool WTSQueryUserToken(int s, out IntPtr t);
    [DllImport("kernel32")] static extern int WTSGetActiveConsoleSessionId();
    [DllImport("advapi32", SetLastError = true)] static extern bool DuplicateTokenEx(IntPtr t, uint a, IntPtr sa, int imp, int type, out IntPtr n);
    [DllImport("advapi32", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool ConvertStringSidToSid(string s, out IntPtr sid);
    [DllImport("advapi32")] static extern int GetLengthSid(IntPtr sid);
    [DllImport("advapi32", SetLastError = true)] static extern bool SetTokenInformation(IntPtr t, int c, ref LABEL l, int n);
    [DllImport("advapi32", SetLastError = true)] static extern bool GetTokenInformation(IntPtr t, int c, out int v, int l, out int n);
    [DllImport("advapi32", SetLastError = true, EntryPoint = "GetTokenInformation")] static extern bool GetTokenInformationP(IntPtr t, int c, IntPtr v, int l, out int n);
    [DllImport("userenv", SetLastError = true)] static extern bool CreateEnvironmentBlock(out IntPtr e, IntPtr t, bool inh);
    [DllImport("advapi32", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool CreateProcessAsUser(IntPtr t, string app, string cmd, IntPtr a, IntPtr b, bool inh, uint f, IntPtr env, string dir, ref SIX si, out PI pi);
    [DllImport("kernel32", SetLastError = true)] static extern bool InitializeProcThreadAttributeList(IntPtr l, int n, int f, ref IntPtr s);
    [DllImport("kernel32", SetLastError = true)] static extern bool UpdateProcThreadAttribute(IntPtr l, uint f, IntPtr a, IntPtr v, IntPtr s, IntPtr o, IntPtr r);
    [DllImport("advapi32", SetLastError = true)] static extern bool OpenProcessToken(IntPtr p, uint a, out IntPtr t);
    [DllImport("advapi32", SetLastError = true)] static extern bool ImpersonateLoggedOnUser(IntPtr t);
    [DllImport("advapi32")] static extern bool RevertToSelf();
    [DllImport("kernel32", SetLastError = true)] static extern IntPtr OpenProcess(uint a, bool i, int pid);
    [DllImport("kernel32")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32")] static extern void SetLastError(int e);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr CreateFile(string p, uint a, uint s, IntPtr sa, uint d, uint f, IntPtr t);
    [DllImport("kernel32", SetLastError = true)] static extern bool ReadFile(IntPtr h, byte[] b, int n, out int r, IntPtr o);
    [DllImport("kernel32", SetLastError = true)] static extern bool GetFileInformationByHandle(IntPtr h, out BHFI i);
    [DllImport("kernel32", SetLastError = true)] static extern IntPtr OpenFileById(IntPtr v, ref FID id, uint a, uint s, IntPtr sa, uint f);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool CreateHardLink(string n, string e, IntPtr sa);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool DeleteFile(string p);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool MoveFileEx(string a, string b, int f);
    [DllImport("advapi32", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW")] static extern bool ConvertSD(string s, int rev, out IntPtr sd, out int n);
    [DllImport("advapi32", EntryPoint = "GetSecurityDescriptorOwner")] static extern bool GetOwner(IntPtr sd, out IntPtr o, out bool def);
    [DllImport("advapi32", EntryPoint = "GetSecurityDescriptorDacl")] static extern bool GetDacl(IntPtr sd, out bool pres, out IntPtr d, out bool def);
    [DllImport("advapi32", EntryPoint = "GetSecurityDescriptorSacl")] static extern bool GetSacl(IntPtr sd, out bool pres, out IntPtr s, out bool def);
    [DllImport("advapi32", CharSet = CharSet.Unicode, EntryPoint = "SetNamedSecurityInfoW")] static extern int SetNamedSecurityInfo(string p, int type, uint info, IntPtr o, IntPtr g, IntPtr d, IntPtr s);
}
