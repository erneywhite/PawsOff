// Буфер обмена между обычной программой и программой в сейфе. Кладёт только тестовые данные, чужие не читает.
using System;
using System.Collections.Specialized;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

static partial class SafeProbe
{
    const string ClipText = "PAWS-CLIP";

    static void ClipRun()
    {
        name = "run"; Directory.CreateDirectory(Out);
        foreach (string f in Directory.GetFiles(Out)) File.Delete(f);
        bool was; foreach (int priv in new[] { 3, 5, 7 }) RtlAdjustPrivilege(priv, true, false, out was);
        IntPtr user; if (!WTSQueryUserToken(WTSGetActiveConsoleSessionId(), out user)) throw new Exception("WTSQueryUserToken");
        File.WriteAllText(Root + @"\clip.txt", ClipText);
        foreach (string kind in new[] { "text", "image", "files" })
        {
            int src = Launch(user, 0x2000, "clip-set " + kind);
            for (int i = 0; i < 40 && !File.Exists(Out + @"\" + kind + ".ready"); i++) Thread.Sleep(100);
            Wait(Launch(user, 0x2000, "clip-get medium " + kind), 6000);
            Wait(Launch(user, 0x3100, "clip-get safe " + kind), 6000);
            Wait(Launch(user, 0x3100, "clip-get safe-restricted " + kind, null, true), 6000);
            Wait(Launch(user, 0x2100, "clip-get mediumplus " + kind), 6000);
            try { System.Diagnostics.Process.GetProcessById(src).Kill(); } catch { }
        }
        Log("DONE");
    }

    // Порог: с какого уровня перестают проходить файлы из буфера и перетаскивание.
    static void DragRun()
    {
        name = "run"; Directory.CreateDirectory(Out);
        foreach (string f in Directory.GetFiles(Out)) File.Delete(f);
        bool was; foreach (int priv in new[] { 3, 5, 7 }) RtlAdjustPrivilege(priv, true, false, out was);
        IntPtr user; if (!WTSQueryUserToken(WTSGetActiveConsoleSessionId(), out user)) throw new Exception("WTSQueryUserToken");
        File.WriteAllText(Root + @"\clip.txt", ClipText);
        int[] levels = { 0x2000, 0x2100, 0x3000, 0x3100 };
        int clip = Launch(user, 0x2000, "clip-set files");
        for (int i = 0; i < 40 && !File.Exists(Out + @"\files.ready"); i++) Thread.Sleep(100);
        foreach (int l in levels) Wait(Launch(user, l, "clip-get " + l.ToString("X") + " files"), 5000);
        try { System.Diagnostics.Process.GetProcessById(clip).Kill(); } catch { }
        // Помощник на уровне сейфа читать файлы из обычного буфера не может, но может положить свой список.
        File.Delete(Out + @"\files.ready");
        clip = Launch(user, 0x3100, "clip-set files");
        for (int i = 0; i < 40 && !File.Exists(Out + @"\files.ready"); i++) Thread.Sleep(100);
        Wait(Launch(user, 0x3100, "clip-get helper-to-3100 files", null, true), 5000);
        Wait(Launch(user, 0x2000, "clip-get helper-to-2000 files"), 5000);
        try { System.Diagnostics.Process.GetProcessById(clip).Kill(); } catch { }
        foreach (int l in levels)
        {
            string tag = l.ToString("X");
            int target = Launch(user, l, "drag-target " + tag), source = Launch(user, 0x2000, "drag-source " + tag);
            Thread.Sleep(1500);
            Wait(Launch(user, 0x3100, "drag-mouse " + tag + " " + target + " " + source), 5000);
            Wait(target, 4000); Wait(source, 4000);
        }
        Log("DONE");
    }

    static Form DragForm(int x)
    {
        return new Form { FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual, Bounds = new Rectangle(x, 300, 200, 200), TopMost = true, ShowInTaskbar = false };
    }

    static void DragTarget(string tag)
    {
        name = "drag-" + tag; if (tag == "handoff") runMs = 9000;
        Sta(() =>
        {
            string got = "ничего не пришло"; var f = DragForm(120); f.AllowDrop = true;
            f.DragEnter += (s, e) => { got = "вошло"; e.Effect = DragDropEffects.Copy; };
            f.DragDrop += (s, e) => { var a = e.Data.GetData(DataFormats.FileDrop) as string[]; got = a != null && a.Length == 1 ? "файл получен" : "без файла"; };
            Run(f); Log("перетаскивание: " + got);
        });
    }

    static void DragSource(string tag)
    {
        if (tag == "handoff") runMs = 9000;
        Sta(() =>
        {
            var f = DragForm(420);
            f.MouseDown += (s, e) => f.DoDragDrop(new DataObject(DataFormats.FileDrop, new[] { Root + @"\clip.txt" }), DragDropEffects.Copy);
            Run(f);
        });
    }

    static int runMs = 4000;
    static void Run(Form f) { var t = new System.Windows.Forms.Timer { Interval = runMs }; t.Tick += (s, e) => f.Close(); t.Start(); Application.Run(f); }

    static void DragMouse(string tag, int target, int source)
    {
        name = "mouse-" + tag; SetProcessDPIAware();
        // Щёлкаем только по своим окнам, чтобы не задеть открытые программы.
        if (Owner(200, 400) != target || Owner(500, 400) != source) { Log("окна не на месте, мышь не трогаю: под точками " + Who(200) + " и " + Who(500) + ", ждали " + target + " и " + source); return; }
        SetCursorPos(500, 400); Thread.Sleep(100); mouse_event(2, 0, 0, 0, IntPtr.Zero); Thread.Sleep(200);
        for (int x = 500; x >= 200; x -= 20) { SetCursorPos(x, 400); mouse_event(1, 0, 0, 0, IntPtr.Zero); Thread.Sleep(20); }
        Thread.Sleep(300); mouse_event(4, 0, 0, 0, IntPtr.Zero);
    }
    static string Who(int x) { int p = Owner(x, 400); try { return p + " " + System.Diagnostics.Process.GetProcessById(p).ProcessName; } catch { return p.ToString(); } }
    static int Owner(int x, int y) { int pid; GetWindowThreadProcessId(WindowFromPoint(new Point(x, y)), out pid); return pid; }
    [DllImport("user32")] static extern IntPtr WindowFromPoint(Point p);
    [DllImport("user32")] static extern int GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("user32")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32")] static extern void mouse_event(int f, int x, int y, int d, IntPtr e);

    static void ClipSet(string kind)
    {
        name = "clip-set";
        Sta(() =>
        {
            // false: данные остаются у программы-источника, как у большинства программ.
            if (kind == "text") Clipboard.SetDataObject(ClipText, false);
            else if (kind == "image") Clipboard.SetDataObject(new Bitmap(8, 8), false);
            else { var d = new DataObject(); d.SetFileDropList(new StringCollection { Root + @"\clip.txt" }); Clipboard.SetDataObject(d, false); }
            File.WriteAllText(Out + @"\" + kind + ".ready", "");
            var end = DateTime.Now.AddSeconds(25); while (DateTime.Now < end) { Application.DoEvents(); Thread.Sleep(10); }
        });
    }

    static void ClipGet(string who, string kind)
    {
        name = "clip-" + who;
        uint fmt = kind == "text" ? 13u : kind == "image" ? 2u : 15u;
        string raw; bool open = OpenClipboard(IntPtr.Zero); int e = Marshal.GetLastWin32Error();
        if (!open) raw = "OpenClipboard error " + e;
        else { bool has = IsClipboardFormatAvailable(fmt); IntPtr h = GetClipboardData(fmt); e = Marshal.GetLastWin32Error(); raw = "формат " + has + ", данные " + (h != IntPtr.Zero ? "OK" : "error " + e); CloseClipboard(); }
        Log(kind + " Win32: " + raw);
        Sta(() =>
        {
            string s;
            try
            {
                IDataObject d = Clipboard.GetDataObject();
                if (d == null) s = "null";
                else if (kind == "text") s = (string)d.GetData(DataFormats.UnicodeText) == ClipText ? "OK" : "нет данных";
                else if (kind == "image") s = d.GetData(DataFormats.Bitmap) is Bitmap ? "OK" : "нет данных";
                else { var f = d.GetData(DataFormats.FileDrop) as string[]; s = f != null && f.Length == 1 ? "OK" : "нет данных"; }
            }
            catch (Exception x) { s = x.GetType().Name + " 0x" + Marshal.GetHRForException(x).ToString("X"); }
            Log(kind + " OLE: " + s);
        });
    }

    static void Sta(Action a) { Exception x = null; var t = new Thread(() => { try { a(); } catch (Exception e) { x = e; } }); t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join(); if (x != null) throw x; }
    [DllImport("user32", SetLastError = true)] static extern bool OpenClipboard(IntPtr h);
    [DllImport("user32")] static extern bool CloseClipboard();
    [DllImport("user32")] static extern bool IsClipboardFormatAvailable(uint f);
    [DllImport("user32", SetLastError = true)] static extern IntPtr GetClipboardData(uint f);
}
