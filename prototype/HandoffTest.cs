// Подхват перетаскивания: обычное окно узнаёт файл, помощник на уровне сейфа продолжает перетаскивание сам.
// Все окна и файлы тестовые.
using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

static partial class SafeProbe
{
    const string HandFlag = Root + @"\hand.flag";

    static void HandoffRun()
    {
        name = "run"; Directory.CreateDirectory(Out);
        foreach (string f in Directory.GetFiles(Out)) File.Delete(f);
        File.Delete(HandFlag);
        bool was; foreach (int priv in new[] { 3, 5, 7 }) RtlAdjustPrivilege(priv, true, false, out was);
        IntPtr user; if (!WTSQueryUserToken(WTSGetActiveConsoleSessionId(), out user)) throw new Exception("WTSQueryUserToken");
        File.WriteAllText(Root + @"\clip.txt", ClipText);

        // 1. Файл ссылкой file:// в буфере.
        int clip = Launch(user, 0x2000, "clip-url-set");
        for (int i = 0; i < 40 && !File.Exists(Out + @"\url.ready"); i++) Thread.Sleep(100);
        Wait(Launch(user, 0x2000, "clip-url-get medium"), 5000);
        Wait(Launch(user, 0x3100, "clip-url-get safe", null, true), 5000);
        try { System.Diagnostics.Process.GetProcessById(clip).Kill(); } catch { }

        // Настоящий CF_HDROP в HGLOBAL, без OLE, от процесса на уровне сейфа.
        clip = Launch(user, 0x3100, "hdrop-set");
        for (int i = 0; i < 40 && !File.Exists(Out + @"\hdrop.ready"); i++) Thread.Sleep(100);
        Wait(Launch(user, 0x2000, "clip-get hdrop-medium files"), 5000);
        Wait(Launch(user, 0x3100, "clip-get hdrop-safe files"), 5000);
        try { System.Diagnostics.Process.GetProcessById(clip).Kill(); } catch { }

        // 2. Источник и приёмник оба на уровне сейфа.
        int t = Launch(user, 0x3100, "drag-target same"), s = Launch(user, 0x3100, "drag-source same");
        Thread.Sleep(1500); Wait(Launch(user, 0x3100, "drag-mouse same " + t + " " + s), 5000); Wait(t, 4000); Wait(s, 4000);

        // 3. Подхват на ходу: проводник (Medium) -> мостик (Medium) -> помощник (0x3100) -> приёмник (0x3100).
        t = Launch(user, 0x3100, "drag-target handoff"); s = Launch(user, 0x2000, "drag-source handoff"); Thread.Sleep(900);
        int helper = Launch(user, 0x3100, "hand-helper"), bridge = Launch(user, 0x2000, "hand-bridge");
        Thread.Sleep(900); Wait(Launch(user, 0x3100, "hand-mouse " + bridge + " " + s), 6000);
        Log("приёмник: " + t); foreach (int p in new[] { t, s, helper, bridge }) Wait(p, 9000);
        Log("DONE");
    }

    static void HdropSet()
    {
        name = "hdrop-set";
        byte[] names = System.Text.Encoding.Unicode.GetBytes(Root + "\\clip.txt\0\0"), b = new byte[20 + names.Length];
        b[0] = 20; b[16] = 1; names.CopyTo(b, 20); // DROPFILES: смещение имён, Unicode
        IntPtr h = GlobalAlloc(0x42, (IntPtr)b.Length), m = GlobalLock(h); Marshal.Copy(b, 0, m, b.Length); GlobalUnlock(h);
        bool o = OpenClipboard(IntPtr.Zero), c = EmptyClipboard(); IntPtr r = SetClipboardData(15, h); int e = Marshal.GetLastWin32Error();
        bool self = IsClipboardFormatAvailable(15); CloseClipboard();
        Log("open=" + o + " empty=" + c + " set=" + (r != IntPtr.Zero ? "OK" : "error " + e) + " сам видит=" + self);
        File.WriteAllText(Out + @"\hdrop.ready", ""); Thread.Sleep(10000);
    }
    [DllImport("kernel32")] static extern IntPtr GlobalAlloc(int f, IntPtr n);
    [DllImport("kernel32")] static extern IntPtr GlobalLock(IntPtr h);
    [DllImport("kernel32")] static extern bool GlobalUnlock(IntPtr h);
    [DllImport("user32")] static extern bool EmptyClipboard();
    [DllImport("user32", SetLastError = true)] static extern IntPtr SetClipboardData(int f, IntPtr h);

    static void ClipUrlSet()
    {
        Sta(() =>
        {
            string url = new Uri(Root + @"\clip.txt").AbsoluteUri; var d = new DataObject();
            d.SetData("UniformResourceLocatorW", false, new MemoryStream(System.Text.Encoding.Unicode.GetBytes(url + "\0")));
            d.SetData("text/uri-list", false, new MemoryStream(System.Text.Encoding.UTF8.GetBytes(url + "\r\n")));
            Clipboard.SetDataObject(d, true); File.WriteAllText(Out + @"\url.ready", "");
            Thread.Sleep(8000);
        });
    }

    static void ClipUrlGet(string who)
    {
        name = "clip-url-" + who;
        Sta(() => { foreach (string f in new[] { "UniformResourceLocatorW", "text/uri-list" }) { object m = Clipboard.GetDataObject().GetData(f, false); Log(f + ": " + (m == null ? "нет данных" : m.GetType().Name)); Log("  форматы: " + string.Join(", ", Clipboard.GetDataObject().GetFormats(false))); } });
    }

    static void HandBridge()
    {
        name = "hand-bridge"; runMs = 9000;
        Sta(() =>
        {
            var f = DragForm(120); f.AllowDrop = true; f.Opacity = 0.5;
            f.DragEnter += (s, e) =>
            {
                e.Effect = DragDropEffects.Copy; var a = e.Data.GetData(DataFormats.FileDrop) as string[];
                Log("мостик узнал файлов: " + (a == null ? 0 : a.Length));
                File.WriteAllText(HandFlag, ""); // shortcut: путь в тесте зашит
            };
            f.DragLeave += (s, e) => { Log("исходное перетаскивание отменено"); f.Hide(); };
            f.DragDrop += (s, e) => Log("файл упал на мостик, подхват не успел");
            Run(f);
        });
    }

    static void HandHelper()
    {
        name = "hand-helper";
        Sta(() =>
        {
            var f = DragForm(120); f.Opacity = 0.02; bool started = false;
            var poll = new System.Windows.Forms.Timer { Interval = 15 };
            f.MouseMove += (s, e) =>
            {
                if (started || e.Button != MouseButtons.Left) return;
                started = true; Log("помощник подхватил"); f.Location = new Point(-3000, 0); // спрятать нельзя: оборвётся перетаскивание
                var r = f.DoDragDrop(new DataObject(DataFormats.FileDrop, new[] { Root + @"\clip.txt" }), DragDropEffects.Copy);
                Log("итог подхвата: " + r);
            };
            poll.Tick += (s, e) =>
            {
                if (!File.Exists(HandFlag)) return;
                poll.Stop(); File.Delete(HandFlag);
                keybd_event(0x1B, 0, 0, IntPtr.Zero); Thread.Sleep(30); keybd_event(0x1B, 0, 2, IntPtr.Zero); // Esc отменяет исходное
                Thread.Sleep(80); f.Show(); f.BringToFront();
            };
            // Окно создано, но до подхвата спрятано.
            f.Shown += (s, e) => { if (!started && !File.Exists(HandFlag) && poll.Tag == null) { poll.Tag = 1; f.Hide(); poll.Start(); } };
            var end = new System.Windows.Forms.Timer { Interval = 8000 }; end.Tick += (s, e) => Application.ExitThread(); end.Start();
            f.Show(); Application.Run();
        });
    }

    static void HandMouse(int bridge, int source)
    {
        name = "hand-mouse"; SetProcessDPIAware();
        if (Owner(200, 400) != bridge || Owner(500, 400) != source) { Log("окна не на месте: " + Who(200) + ", " + Who(500)); return; }
        Action<int> to = x => { SetCursorPos(x, 400); mouse_event(1, 0, 0, 0, IntPtr.Zero); Thread.Sleep(20); };
        SetCursorPos(500, 400); Thread.Sleep(100); mouse_event(2, 0, 0, 0, IntPtr.Zero); Thread.Sleep(200);
        for (int x = 500; x >= 290; x -= 10) to(x);
        for (int i = 0; i < 60; i++) to(280 + i % 3); // рука чуть дрожит, пока идёт подхват
        for (int x = 280; x >= 200; x -= 5) to(x);
        Thread.Sleep(300); Log("под курсором перед отпусканием: " + Who(200)); mouse_event(4, 0, 0, 0, IntPtr.Zero);
    }
    [DllImport("user32")] static extern void keybd_event(byte k, byte s, int f, IntPtr e);
}
