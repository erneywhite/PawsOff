// Та ли это программа: путь, образ именно этого процесса и подпись нужного издателя.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

sealed class AppRule
{
    public readonly string Exe, Publisher; // Publisher null: только путь, для тестовых программ без подписи
    // Помним только удачные проверки: временный сбой в начале загрузки не должен запереть программу до перезапуска.
    readonly HashSet<string> cache = new HashSet<string>();
    // Программа, стартовавшая без охраны, не нашла своих данных и может записать поверх них пустые. Такую не пускаем
    // до перезапуска. Проверенных до падения службы помним в файле, доступном только SYSTEM.
    readonly string knownFile; public long GuardedSince;
    public AppRule(string exe, string publisher, string known = null)
    {
        Exe = exe; Publisher = publisher; knownFile = known;
        if (known != null && File.Exists(known)) foreach (string k in File.ReadAllLines(known).Reverse().Take(50)) cache.Add(k);
    }

    // null: своя программа, иначе причина отказа.
    public string Reject(int pid, out string path)
    {
        path = "?"; IntPtr h = Native.OpenProcess(0x1400, false, pid); if (h == IntPtr.Zero) return "процесс не открылся";
        try
        {
            path = Guard.ExePath(pid);
            if (!string.Equals(path, Exe, StringComparison.OrdinalIgnoreCase)) return "чужая программа";
            // Время запуска в ключе, чтобы чужой процесс не получил ответ по старому PID.
            long start, a, b, c; if (!Native.GetProcessTimes(h, out start, out a, out b, out c)) return "нет времени запуска";
            string key = pid + ":" + start, bad = Publisher == null ? null : Trusted(h, path, key, start); return bad ?? (CheckModules ? Loaded(pid, key) : null);
        }
        finally { Native.CloseHandle(h); }
    }
    string Trusted(IntPtr h, string path, string key, long start)
    {
            lock (cache) if (cache.Contains(key)) return null;
            string why = Verify(h, path); if (why != null) return why;
            if (start < GuardedSince) return "запущена раньше охраны, нужен перезапуск";
            lock (cache) if (cache.Add(key) && knownFile != null) File.AppendAllText(knownFile, key + "\r\n");
            return null;
    }

    // Модули проверяем при открытии файла, но не чаще раза в 250 мс: DLL могла загрузиться уже после первой проверки.
    public bool CheckModules; sealed class Seen { public readonly HashSet<string> Files = new HashSet<string>(); public int At = Environment.TickCount - 1000; public string Bad; }
    readonly Dictionary<string, Seen> modules = new Dictionary<string, Seen>();
    string Loaded(int pid, string key)
    {
        Seen s; lock (modules) if (!modules.TryGetValue(key, out s)) modules[key] = s = new Seen();
        lock (s) { if (s.Bad == null && Environment.TickCount - s.At > 250) { s.Bad = Modules.Check(pid, s.Files); s.At = Environment.TickCount; } return s.Bad; }
    }

    string Verify(IntPtr process, string path)
    {
        // Чтение без разрешения на запись и удаление: файл не подменят, пока идёт проверка.
        IntPtr f = Native.CreateFile(path, 0x80000000 | 0x20 | 0x100000, 1 | 4, IntPtr.Zero, 3, 0, IntPtr.Zero); if (f == new IntPtr(-1)) return "файл не открылся, ошибка " + Marshal.GetLastWin32Error();
        try
        {
            // ProcessImageFileMapping: процесс запущен именно из этого файла, а не из переименованного после старта.
            int r = Native.NtQueryInformationProcess(process, 44, ref f, IntPtr.Size, IntPtr.Zero); if (r != 0) return "файл подменён после запуска, 0x" + r.ToString("X");
            string who; uint t = Signature(f, path, out who); if (t != 0) return "подпись не прошла, 0x" + t.ToString("X");
            return who == Publisher ? null : "другой издатель: " + who;
        }
        finally { Native.CloseHandle(f); }
    }

    // Код WinVerifyTrust и организация из сертификата, которым подписан именно проверенный файл.
    public static uint Signature(IntPtr file, string path, out string org)
    {
        org = null; var fi = new Native.FILE_INFO { cb = Marshal.SizeOf(typeof(Native.FILE_INFO)), path = path, file = file };
        IntPtr p = Marshal.AllocHGlobal(fi.cb); Marshal.StructureToPtr(fi, p, false);
        // Без окон и без сети: проверка отзыва выключена. shortcut: отозванный сертификат не заметим, решить до выпуска.
        var d = new Native.TRUST_DATA { cb = Marshal.SizeOf(typeof(Native.TRUST_DATA)), ui = 2, choice = 1, info = p, state = 1, flags = 0x1000 };
        var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
        try
        {
            uint r = Native.WinVerifyTrust(new IntPtr(-1), ref action, ref d);
            if (r == 0)
            {
                IntPtr signer = Native.WTHelperGetProvSignerFromChain(Native.WTHelperProvDataFromStateData(d.stateData), 0, false, 0), cert = Native.WTHelperGetProvCertFromChain(signer, 0);
                using (var x = new X509Certificate2(Marshal.ReadIntPtr(cert, IntPtr.Size)))
                    org = x.SubjectName.Decode(X500DistinguishedNameFlags.UseNewLines).Split('\n').Select(s => s.Trim()).Where(s => s.StartsWith("O=")).Select(s => s.Substring(2).Trim('"')).FirstOrDefault();
            }
            return r;
        }
        finally { d.state = 2; Native.WinVerifyTrust(new IntPtr(-1), ref action, ref d); Marshal.DestroyStructure(p, typeof(Native.FILE_INFO)); Marshal.FreeHGlobal(p); }
    }

    static class Native
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] public struct FILE_INFO { public int cb; [MarshalAs(UnmanagedType.LPWStr)] public string path; public IntPtr file, subject; }
        [StructLayout(LayoutKind.Sequential)] public struct TRUST_DATA { public int cb; public IntPtr policy, sip; public int ui, revocation, choice; public IntPtr info; public int state; public IntPtr stateData, url; public int flags, uiContext; public IntPtr sigSettings; }
        [DllImport("wintrust")] public static extern uint WinVerifyTrust(IntPtr w, ref Guid a, ref TRUST_DATA d);
        [DllImport("wintrust")] public static extern IntPtr WTHelperProvDataFromStateData(IntPtr s);
        [DllImport("wintrust")] public static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr p, int i, bool counter, int ci);
        [DllImport("wintrust")] public static extern IntPtr WTHelperGetProvCertFromChain(IntPtr s, int i);
        [DllImport("ntdll")] public static extern int NtQueryInformationProcess(IntPtr p, int c, ref IntPtr v, int n, IntPtr r);
        [DllImport("kernel32")] public static extern bool GetProcessTimes(IntPtr p, out long c, out long e, out long k, out long u);
        [DllImport("kernel32")] public static extern IntPtr OpenProcess(int a, bool i, int pid);
        [DllImport("kernel32")] public static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] public static extern IntPtr CreateFile(string p, uint a, uint s, IntPtr sa, uint d, uint f, IntPtr t);
    }

    public static string Describe(string path)
    {
        IntPtr f = Native.CreateFile(path, 0x80000000, 1, IntPtr.Zero, 3, 0, IntPtr.Zero); string who; uint r;
        try { r = Signature(f, path, out who); } finally { Native.CloseHandle(f); }
        return "0x" + r.ToString("X") + " " + who;
    }
}
