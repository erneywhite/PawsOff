// Настоящий Telegram за охраняемой папкой. Только для ВМ. Содержимое файлов не читаем и не показываем, кроме хешей при переносе.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Threading;
using Fsp;

static partial class Guard
{
    const string Store = @"C:\ProgramData\PawsOffTest", TgReal = Store + @"\telegram", TgBackup = Store + @"\backup", Config = Store + @"\config.txt", ListFile = Root + @"\out\names.dat";

    static IntPtr UserToken(out string sid, out string dir)
    {
        IntPtr user; if (!WTSQueryUserToken(WTSGetActiveConsoleSessionId(), out user)) throw new Exception("WTSQueryUserToken " + Marshal.GetLastWin32Error());
        sid = new System.Security.Principal.WindowsIdentity(user).User.Value;
        dir = (string)Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + sid, "ProfileImagePath", null) + @"\AppData\Roaming\Telegram Desktop";
        return user;
    }

    // Один раз: закрыть Telegram, снять прежний сейф, перенести tdata.
    static void TgInstall()
    {
        name = "install"; string sid, dir; IntPtr user = UserToken(out sid, out dir); string exe = dir + @"\Telegram.exe", tdata = dir + @"\tdata";
        foreach (Process p in Process.GetProcessesByName("Telegram"))
        {
            // Старый сейф запускал его на 0x3100, просьба закрыться должна идти с того же уровня.
            IntPtr hi; if (!DuplicateTokenEx(user, 0x02000000, IntPtr.Zero, 2, 1, out hi)) throw new Exception("DuplicateTokenEx");
            IntPtr s; ConvertStringSidToSid("S-1-16-12544", out s); var l = new LABEL { Sid = s, Attr = 0x20 };
            if (!SetTokenInformation(hi, 25, ref l, Marshal.SizeOf(l) + 12)) throw new Exception("SetTokenInformation " + Marshal.GetLastWin32Error());
            Launch(hi, exe, "-quit"); if (!p.WaitForExit(12000)) throw new Exception("Telegram не закрылся, ничего не менял");
        }
        Log("Telegram закрыт");
        if (Directory.Exists(TgReal) || Directory.Exists(TgBackup)) throw new Exception("хранилище уже есть, ничего не менял");
        bool was; RtlAdjustPrivilege(9, true, false, out was); RtlAdjustPrivilege(18, true, false, out was); // сменить метку на файлах с правами «только владелец»
        foreach (string f in new[] { dir }.Concat(Directory.GetFileSystemEntries(dir, "*", SearchOption.AllDirectories)))
        {
            bool d = Directory.Exists(f); int r = Label(f, d ? "S:(ML;OICI;NW;;;S-1-16-8192)" : "S:(ML;;NW;;;S-1-16-8192)"); if (r != 0) throw new Exception("метка " + r + " " + f);
        }
        var only = new DirectorySecurity(); only.SetSecurityDescriptorSddlForm("O:SYG:SYD:P(A;OICI;FA;;;SY)"); Directory.CreateDirectory(Store, only);
        CopyTree(tdata, TgReal, user); CopyTree(tdata, TgBackup, user);
        string a; using (System.Security.Principal.WindowsIdentity.Impersonate(user)) a = Digest(tdata);
        if (a != Digest(TgReal) || a != Digest(TgBackup)) throw new Exception("копии не совпали, исходная папка на месте");
        Log("файлов перенесено: " + Directory.GetFiles(TgReal, "*", SearchOption.AllDirectories).Length + ", обе копии совпали");
        File.WriteAllLines(Config, new[] { sid, dir });
        Directory.Delete(tdata, true); Log("исходная tdata убрана");
    }

    static void CopyTree(string from, string to, IntPtr user)
    {
        // Читаем от имени пользователя: часть файлов Telegram открыта только владельцу. Пишем от SYSTEM.
        Directory.CreateDirectory(to);
        foreach (string d in Directory.GetDirectories(from, "*", SearchOption.AllDirectories)) Directory.CreateDirectory(to + d.Substring(from.Length));
        foreach (string f in Directory.GetFiles(from, "*", SearchOption.AllDirectories)) 
        {
            FileStream src; using (user == IntPtr.Zero ? null : System.Security.Principal.WindowsIdentity.Impersonate(user)) src = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read);
            using (src) using (var dst = new FileStream(to + f.Substring(from.Length), FileMode.CreateNew)) src.CopyTo(dst);
        }
    }
    static string Digest(string dir)
    {
        using (var h = SHA256.Create())
        {
            var names = Directory.GetFileSystemEntries(dir, "*", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.Ordinal);
            string all = string.Join("\n", names.Select(f => f.Substring(dir.Length) + "|" + (Directory.Exists(f) ? "dir" : BitConverter.ToString(h.ComputeHash(File.ReadAllBytes(f))))));
            return BitConverter.ToString(h.ComputeHash(System.Text.Encoding.UTF8.GetBytes(all)));
        }
    }

    // Постоянная охрана, вызывается службой.
    static void TgServe(ManualResetEvent ready)
    {
        string[] c = File.ReadAllLines(Config); string tdata = c[1] + @"\tdata";
        var rule = new AppRule(c[1] + @"\Telegram.exe", "Telegram FZ-LLC", Store + @"\known.txt"); rule.GuardedSince = DateTime.UtcNow.ToFileTimeUtc() + 100000000;
        var fs = new GuardedFs(TgReal, rule, c[0]); 
        int r = Protect(fs, "telegram", tdata); rule.GuardedSince = DateTime.UtcNow.ToFileTimeUtc(); Log(Now() + " охрана включена: 0x" + r.ToString("X")); if (r < 0) return; ready.Set();
        var seen = new HashSet<string>();
        while (true)
        {
            if (!IsLink(tdata) || !IsLink(Mnt + @"\telegram")) { if (stopping) Thread.Sleep(Timeout.Infinite); Log(Now() + " ТОЧКА ПРОПАЛА"); return; }
            Thread.Sleep(500); string[] now; lock (fs.Denied) { now = fs.Denied.ToArray(); fs.Denied.Clear(); }
            foreach (string s in now) if (seen.Add(s)) Log(DateTime.Now.ToString("HH:mm:ss") + " ОТКАЗ " + s);
        }
    }

    // Просьба закрыться, как из меню. Принудительно не завершаем.
    static void TgQuit()
    {
        name = "quit"; string sid, dir; IntPtr user = UserToken(out sid, out dir);
        foreach (Process p in Process.GetProcessesByName("Telegram")) { Launch(user, dir + @"\Telegram.exe", "-quit"); Log("Telegram закрылся: " + p.WaitForExit(12000)); }
    }

    static void TgCheck()
    {
        name = "check"; string sid, dir; IntPtr user = UserToken(out sid, out dir);
        // Тот же путь, что двойной щелчок по обычному ярлыку.
        string lnk = dir.Substring(0, dir.IndexOf(@"\AppData")) + @"\Desktop\Telegram.lnk"; Log("обычный ярлык: " + File.Exists(lnk));
        Launch(user, @"C:\Windows\explorer.exe", "\"" + lnk + "\""); Thread.Sleep(10000);
        foreach (Process p in Process.GetProcessesByName("Telegram")) Log("Telegram pid=" + p.Id + " память=" + p.WorkingSet64 / 1048576 + " МБ");
        File.WriteAllLines(ListFile, Directory.GetFiles(TgReal, "*", SearchOption.AllDirectories).Select(f => f.Substring(TgReal.Length)));
        IntPtr admin; int n; if (!GetTokenInformation(user, 19, out admin, IntPtr.Size, out n)) throw new Exception("нет связанного токена");
        Wait(Launch(user, Self, "tg-thief medium"), 20000); Wait(Launch(admin, Self, "tg-thief admin"), 20000);
        File.Delete(ListFile);
        Log("Telegram жив: " + Process.GetProcessesByName("Telegram").Length); Log("DONE");
    }

    static void TgThief(string tag)
    {
        name = "tg-thief-" + tag; string dir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) + @"\Telegram Desktop\tdata";
        Log("права администратора: " + new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator));
        string[] names = File.ReadAllLines(ListFile);
        foreach (string root in new[] { dir, TgReal })
        {
            int ok = 0; foreach (string f in names) try { using (File.Open(root + f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) ok++; } catch { }
            Log((root == dir ? "tdata" : "настоящая папка") + ": открыто " + ok + " из " + names.Length);
        }
        Try("список tdata", () => Directory.GetFileSystemEntries(dir).Length + " записей");
    }

    static int Label(string p, string sddl)
    {
        IntPtr sd, s; int n; bool x, y; if (!ConvertSD(sddl, 1, out sd, out n)) return -1; GetSacl(sd, out x, out s, out y);
        return SetNamedSecurityInfo(p, 1, 0x10, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, s);
    }
    [StructLayout(LayoutKind.Sequential)] struct LABEL { public IntPtr Sid; public int Attr; }
    [DllImport("advapi32", SetLastError = true)] static extern bool DuplicateTokenEx(IntPtr t, uint a, IntPtr sa, int imp, int type, out IntPtr n);
    [DllImport("advapi32", CharSet = CharSet.Unicode)] static extern bool ConvertStringSidToSid(string s, out IntPtr sid);
    [DllImport("advapi32", SetLastError = true)] static extern bool SetTokenInformation(IntPtr t, int c, ref LABEL l, int n);
    [DllImport("ntdll")] static extern int RtlAdjustPrivilege(int p, bool on, bool thread, out bool was);
    [DllImport("userenv")] static extern bool CreateEnvironmentBlock(out IntPtr e, IntPtr t, bool inh);
    [DllImport("advapi32", CharSet = CharSet.Unicode, EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW")] static extern bool ConvertSD(string s, int rev, out IntPtr sd, out int n);
    [DllImport("advapi32", EntryPoint = "GetSecurityDescriptorSacl")] static extern bool GetSacl(IntPtr sd, out bool pres, out IntPtr s, out bool def);
    [DllImport("advapi32", CharSet = CharSet.Unicode, EntryPoint = "SetNamedSecurityInfoW")] static extern int SetNamedSecurityInfo(string p, int type, int info, IntPtr o, IntPtr g, IntPtr d, IntPtr s);
}
