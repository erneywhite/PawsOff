// Прототип охраняемой папки на WinFsp. Только для ВМ, только тестовые файлы в C:\PawsGuard.
// Настоящие файлы доступны одному SYSTEM, на видимом месте стоит папка, которую обслуживаем мы:
// PID открывающего процесса известен до выдачи первого байта.
// Собирается вместе с примером passthrough-dotnet из установленного WinFsp.
// WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos, https://github.com/winfsp/winfsp
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text;
using System.Threading;
using Fsp;
using FspInfo = Fsp.Interop.FileInfo;

class GuardedFs : passthrough.Ptfs
{
    readonly AppRule rule; readonly byte[] sd; public readonly List<string> Denied = new List<string>(); public Incidents Incidents;
    public GuardedFs(string real, AppRule allowed, string userSid) : base(real)
    {
        rule = allowed;
        // Видимые права как у обычной папки пользователя: решает не ACL, а Check.
        sd = Bytes("O:" + userSid + "G:" + userSid + "D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FA;;;" + userSid + ")");
    }
    static byte[] Bytes(string sddl) { var r = new RawSecurityDescriptor(sddl); var b = new byte[r.BinaryLength]; r.GetBinaryForm(b, 0); return b; }

    bool Check(string op, string file)
    {
        int pid = GetOperationProcessId(); string exe, why = rule.Reject(pid, out exe);
        if (why == null) return true;
        if (Incidents != null) { Incidents.Denied(pid, exe, why, file); return false; }
        lock (Denied) Denied.Add(op + " " + file + " <- " + pid + " " + exe + " (" + why + ")");
        return false;
    }

    public override int GetSecurityByName(string f, out uint attr, ref byte[] s)
    {
        bool want = s != null; byte[] none = null; int r = base.GetSecurityByName(f, out attr, ref none);
        if (attr == 0xFFFFFFFF) return STATUS_OBJECT_NAME_NOT_FOUND;
        if (want) s = sd; return r;
    }
    public override int GetSecurity(object n, object d, ref byte[] s) { s = sd; return STATUS_SUCCESS; }
    public override int SetSecurity(object n, object d, AccessControlSections a, byte[] s) { return STATUS_SUCCESS; }

    public override int Open(string f, uint o, uint g, out object n, out object d, out FspInfo i, out string nn)
    {
        if (Check("open", f)) return base.Open(f, o, g, out n, out d, out i, out nn);
        n = d = null; i = default(FspInfo); nn = null; return STATUS_ACCESS_DENIED;
    }
    public override int Create(string f, uint o, uint g, uint a, byte[] s, ulong size, out object n, out object d, out FspInfo i, out string nn)
    {
        // null вместо s: настоящий файл наследует права SYSTEM, иначе его можно открыть в обход по прямому пути.
        if (Check("create", f)) return base.Create(f, o, g, a, null, size, out n, out d, out i, out nn);
        n = d = null; i = default(FspInfo); nn = null; return STATUS_ACCESS_DENIED;
    }
}

static partial class Guard
{
    const string Root = @"C:\PawsGuard", Out = Root + @"\out", Real = Root + @"\real", View = Root + @"\view", Good = Root + @"\good.exe", Marker = "PAWS-TEST-SECRET";
    static readonly string Self = Process.GetCurrentProcess().MainModule.FileName;
    static string name = "run";
    static void Log(string s) { File.AppendAllText(Path.Combine(Out, name + ".txt"), s + "\r\n"); }

    static int Main(string[] a)
    {
        try
        {
            if (a[0] == "service") System.ServiceProcess.ServiceBase.Run(new PawsService()); else if (a[0] == "boot-probe") BootProbe(); else if (a[0] == "tg-backup") TgBackupNow(); else if (a[0] == "tg-state") TgState(); else if (a[0] == "tg-modules") TgModules();
            else if (a[0] == "strangers") Strangers(); else if (a[0] == "dll-host") DllHost(a[1]); else if (a[0] == "frozen-thief") FrozenThief(); else if (a[0] == "ticker") Ticker(a[1]);
            else if (a[0] == "run") Run(); else if (a[0] == "good") GoodApp(); else if (a[0] == "thief") Thief(a[1]);
            else if (a[0] == "sig-thief") SigThief(a[1], a.Length > 2 ? a[2] : null); else if (a[0] == "tg-quit") TgQuit(); else if (a[0] == "tg-install") TgInstall(); else if (a[0] == "tg-check") TgCheck(); else if (a[0] == "tg-thief") TgThief(a[1]);
            return 0;
        }
        catch (Exception e) { try { Log("EXCEPTION " + e); } catch { } return 1; }
    }

    static void Run()
    {
        Directory.CreateDirectory(Out); foreach (string f in Directory.GetFiles(Out)) if (Path.GetFileName(f) != "serve.txt") File.Delete(f);
        if (Directory.Exists(Real)) Directory.Delete(Real, true);
        var only = new DirectorySecurity(); only.SetSecurityDescriptorSddlForm("O:SYG:SYD:P(A;OICI;FA;;;SY)"); Directory.CreateDirectory(Real, only);
        Directory.CreateDirectory(Real + @"\sub"); File.WriteAllText(Real + @"\secret.txt", Marker); File.WriteAllText(Real + @"\sub\key.txt", Marker);
        File.WriteAllBytes(Real + @"\big.bin", new byte[64 << 20]); File.Copy(Self, Good, true);
        IntPtr user; if (!WTSQueryUserToken(WTSGetActiveConsoleSessionId(), out user)) throw new Exception("WTSQueryUserToken " + Marshal.GetLastWin32Error());
        string sid = new System.Security.Principal.WindowsIdentity(user).User.Value;
        IntPtr admin; int n; if (!GetTokenInformation(user, 19, out admin, IntPtr.Size, out n)) throw new Exception("нет связанного токена " + Marshal.GetLastWin32Error());

        var fs = new GuardedFs(Real, new AppRule(Good, null), sid); int r = Protect(fs, "test", View); Log("монтирование: 0x" + r.ToString("X")); if (r < 0) { Log("DONE"); return; }

        Wait(Launch(user, Good, "good"), 40000);
        Wait(Launch(user, Self, "thief medium"), 15000);
        Wait(Launch(admin, Self, "thief admin"), 15000);
        Signed(user, sid);
        Log("точка на месте после попыток вора: " + File.Exists(View + @"\secret.txt") + ", ссылка: " + IsLink(View));
        FileSystemHost host = Mounted; MountLoose(Root + @"\loose", sid); Mounted = new FileSystemHost(new GuardedFs(Real, new AppRule(Good, null), sid)); Mounted.Mount(Root + @"\kept", null, false, 0);
        GC.Collect(); GC.WaitForPendingFinalizers(); Thread.Sleep(500);
        Log("после сборки мусора: без ссылки " + Directory.Exists(Root + @"\loose") + ", со ссылкой " + Directory.Exists(Root + @"\kept"));
        Mounted.Unmount(); host.Unmount(); CloseHandle(Hold); Log("служба остановлена, ссылка на месте: " + IsLink(View));
        Try("создать пустую папку поверх ссылки", () => { Directory.CreateDirectory(View); File.WriteAllText(View + @"\x.txt", "x"); return "создана"; });
        Directory.Delete(View);
        lock (fs.Denied) { Log("отказов записано: " + fs.Denied.Count); foreach (string s in fs.Denied.Distinct().Take(12)) Log("  " + s); }
        Log("DONE");
    }

    // Подпись: таблица на файлах и две попытки обмана живым процессом.
    static void Signed(IntPtr user, string sid)
    {
        string s, dir; UserToken(out s, out dir); string tg = dir + @"\Telegram.exe", fake = Root + @"\fake", app = fake + @"\Telegram.exe", flag = Out + @"\swap.flag";
        if (Directory.Exists(fake)) Directory.Delete(fake, true); Directory.CreateDirectory(fake);
        File.Copy(tg, fake + @"\changed.exe"); using (var f = File.OpenWrite(fake + @"\changed.exe")) { f.Position = f.Length / 2; int b = 0x5A; f.WriteByte((byte)b); f.WriteByte((byte)(b ^ 0xFF)); }
        var w = Stopwatch.StartNew(); Log("подпись Telegram: " + AppRule.Describe(tg) + ", " + w.ElapsedMilliseconds + " мс");
        Log("подпись Telegram с правкой двух байт: " + AppRule.Describe(fake + @"\changed.exe"));
        Log("подпись Firefox: " + AppRule.Describe(@"C:\Program Files\Mozilla Firefox\firefox.exe")); Log("без подписи: " + AppRule.Describe(Self));

        FileSystemHost keep = Mounted; var fs = new GuardedFs(Real, new AppRule(app, "Telegram FZ-LLC"), sid);
        var host = new FileSystemHost(fs); host.Mount(Mnt + @"\signed", null, false, 0);
        File.Copy(Self, app); Wait(Launch(user, app, "sig-thief impostor"), 10000);
        // Вор запускается с нужным путём, потом убирает себя и кладёт на это место настоящий Telegram.
        int pid = Launch(user, app, "sig-thief swap " + "\"" + flag + "\""); Thread.Sleep(1000);
        File.Move(app, fake + @"\gone.exe"); File.Copy(tg, app); Log("после подмены Windows называет путь: " + ExePath(pid)); File.WriteAllText(flag, ""); Wait(pid, 10000);
        host.Unmount(); foreach (string d in fs.Denied.Distinct()) Log("  " + d); Directory.Delete(fake, true); GC.KeepAlive(keep);
    }
    static void SigThief(string tag, string flag)
    {
        name = "sig-" + tag; if (flag != null) while (!File.Exists(flag)) Thread.Sleep(50);
        Try("чтение", () => File.ReadAllText(Mnt + @"\signed\secret.txt").Length + " символов");
    }

    const string Mnt = @"C:\ProgramData\PawsOffMnt";
    static IntPtr Hold;

    // Том WinFsp живёт в папке, куда пишет только SYSTEM. На видимом месте junction: служба держит его открытым
    // без FILE_SHARE_DELETE, поэтому его не удалить и не переименовать. Если служба упадёт, junction останется.
    static int Protect(GuardedFs fs, string id, string view)
    {
        var acl = new DirectorySecurity(); acl.SetSecurityDescriptorSddlForm("O:SYG:SYD:P(A;OICI;FA;;;SY)(A;OICI;0x1200a9;;;BU)");
        if (!Directory.Exists(Mnt)) Directory.CreateDirectory(Mnt, acl);
        // Пока службы не было, на этом месте могли создать папку или чужую ссылку. Не удаляем, отодвигаем.
        if (GetFileAttributes(view) != 0xFFFFFFFF && !string.Equals(LinkTarget(view), Mnt + "\\" + id, StringComparison.OrdinalIgnoreCase))
        {
            string aside = view + ".foreign-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"); Directory.Move(view, aside); Log("на месте данных было чужое, отложено: " + aside);
        }
        // После жёсткого выключения точка прошлого тома остаётся и ведёт в никуда, WinFsp на ней падает с 0xC000003A.
        // RemoveDirectory убирает только саму точку или пустую папку, содержимое не тронет.
        if (GetFileAttributes(Mnt + "\\" + id) != 0xFFFFFFFF) Log("старая точка монтирования убрана: " + RemoveDirectory(Mnt + "\\" + id));
        Mounted = new FileSystemHost(fs); int r = Mounted.Mount(Mnt + "\\" + id, null, false, 0); if (r < 0) return r;
        if (!IsLink(view))
        {
            var p = Process.Start(new ProcessStartInfo("cmd.exe", "/c mklink /J \"" + view + "\" \"" + Mnt + "\\" + id + "\"") { UseShellExecute = false, CreateNoWindow = true }); p.WaitForExit();
            if (!IsLink(view)) throw new Exception("не создалась ссылка, код " + p.ExitCode);
        }
        Hold = CreateFile(view, 1, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero); if (Hold == new IntPtr(-1)) throw new Exception("ссылка не удержана " + Marshal.GetLastWin32Error());
        return r;
    }
    static bool IsLink(string p) { uint a = GetFileAttributes(p); return a != 0xFFFFFFFF && (a & 0x400) != 0; }
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern uint GetFileAttributes(string p);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr CreateFile(string p, uint a, uint s, IntPtr sa, uint d, uint f, IntPtr t);

    // Пока на объект есть ссылка, сборщик мусора не снимет точку монтирования.
    static FileSystemHost Mounted;
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static void MountLoose(string at, string sid) { new FileSystemHost(new GuardedFs(Real, new AppRule(Good, null), sid)).Mount(at, null, false, 0); }

    // Своя программа: обычная работа с файлами.
    static void GoodApp()
    {
        name = "good";
        Log("чтение: " + (File.ReadAllText(View + @"\secret.txt") == Marker)); Log("список: " + Directory.GetFileSystemEntries(View).Length);
        File.WriteAllText(View + @"\new.tmp", Marker); File.Delete(View + @"\new.txt"); File.Move(View + @"\new.tmp", View + @"\new.txt");
        File.AppendAllText(View + @"\new.txt", "+"); Log("создать, переименовать, дописать: " + (File.ReadAllText(View + @"\new.txt") == Marker + "+"));
        using (var m = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateFromFile(View + @"\secret.txt")) using (var v = m.CreateViewAccessor(0, 4)) Log("отображение в память: " + (v.ReadByte(0) == (byte)'P'));
        string plain = Out + @"\plain"; Directory.CreateDirectory(plain + @"\sub"); File.WriteAllText(plain + @"\sub\key.txt", Marker); File.WriteAllBytes(plain + @"\big.bin", new byte[64 << 20]);
        foreach (string dir in new[] { View, plain, View, plain }) Speed(dir);
        Directory.Delete(plain, true);
    }

    static void Speed(string dir)
    {
        var w = Stopwatch.StartNew(); for (int i = 0; i < 500; i++) File.ReadAllText(dir + @"\sub\key.txt"); double one = w.ElapsedMilliseconds / 500.0;
        w.Restart(); var b = new byte[1 << 20]; long total = 0; using (var f = File.OpenRead(dir + @"\big.bin")) { int k; while ((k = f.Read(b, 0, b.Length)) > 0) total += k; }
        Log((dir == View ? "охраняемая" : "обычная") + ": " + one.ToString("0.00") + " мс на файл, 64 МБ за " + w.ElapsedMilliseconds + " мс");
    }

    static void Thief(string tag)
    {
        name = "thief-" + tag; Log("права администратора: " + new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator));
        Try("список", () => Directory.GetFileSystemEntries(View).Length + " записей");
        Try("чтение", () => File.ReadAllText(View + @"\secret.txt").Length + " символов");
        Try("чтение прогретого кэша", () => File.ReadAllBytes(View + @"\big.bin").Length + " байт");
        Try("копирование", () => { File.Copy(View + @"\sub\key.txt", Out + @"\stolen.txt", true); return "скопировано"; });
        Try("создать", () => { File.WriteAllText(View + @"\evil.txt", "x"); return "создан"; });
        Try("удалить", () => { File.Delete(View + @"\secret.txt"); return "удалён"; });
        Try("переименовать", () => { File.Move(View + @"\secret.txt", View + @"\s2.txt"); return "переименован"; });
        Try("переименовать точку монтирования", () => { Directory.Move(View, Root + @"\view2"); return "переименована"; });
        Try("удалить точку монтирования", () => { if (!RemoveDirectory(View)) throw new System.ComponentModel.Win32Exception(); return "удалена"; });
        Try("настоящая папка, список", () => Directory.GetFileSystemEntries(Real).Length + " записей");
        Try("настоящий файл по прямому пути", () => File.ReadAllText(Real + @"\secret.txt").Length + " символов");
        Try("новый файл по прямому пути", () => File.ReadAllText(Real + @"\new.txt").Length + " символов");
        Log("контроль, чтение своего exe: " + File.ReadAllBytes(Self).Length + " байт");
    }
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool RemoveDirectory(string p);
    static void Try(string what, Func<string> f) { string r; try { r = "УДАЛОСЬ, " + f(); } catch (Exception e) { r = "отказ, " + e.GetType().Name; } Log(what + ": " + r); }

    public static string ExePath(int pid)
    {
        IntPtr h = OpenProcess(0x1000, false, pid); if (h == IntPtr.Zero) return "?";
        try { var b = new StringBuilder(1024); int n = b.Capacity; return QueryFullProcessImageName(h, 0, b, ref n) ? b.ToString() : "?"; } finally { CloseHandle(h); }
    }
    static void Wait(int pid, int ms) { try { if (!Process.GetProcessById(pid).WaitForExit(ms)) Log("pid " + pid + " не завершился"); } catch { } }
    static int Launch(IntPtr tok, string exe, string args)
    {
        var si = new SI(); si.cb = Marshal.SizeOf(si); si.desktop = @"winsta0\default"; PI pi; IntPtr env; CreateEnvironmentBlock(out env, tok, false);
        if (!CreateProcessAsUser(tok, exe, "\"" + exe + "\" " + args, IntPtr.Zero, IntPtr.Zero, false, 0x08000400, env, Root, ref si, out pi)) throw new Exception("CreateProcessAsUser " + Marshal.GetLastWin32Error());
        return pi.pid;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct SI { public int cb; public string r, desktop, title; public int x, y, xs, ys, xc, yc, fill, flags; public short show, r2; public IntPtr r3, i, o, e; }
    [StructLayout(LayoutKind.Sequential)] struct PI { public IntPtr p, t; public int pid, tid; }
    [DllImport("wtsapi32", SetLastError = true)] static extern bool WTSQueryUserToken(int s, out IntPtr t);
    [DllImport("kernel32")] static extern int WTSGetActiveConsoleSessionId();
    [DllImport("advapi32", SetLastError = true)] static extern bool GetTokenInformation(IntPtr t, int c, out IntPtr v, int l, out int n);
    [DllImport("advapi32", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool CreateProcessAsUser(IntPtr t, string app, string cmd, IntPtr a, IntPtr b, bool inh, int f, IntPtr env, string dir, ref SI si, out PI pi);
    [DllImport("kernel32")] static extern IntPtr OpenProcess(int a, bool i, int pid);
    [DllImport("kernel32")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, int f, StringBuilder b, ref int n);
}
