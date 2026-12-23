// Охрана как служба Windows. Докладывает «запущена» только после включения охраны: группа службы стоит
// перед службой профилей, поэтому вход в Windows ждёт нас.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using System.Threading;

sealed class PawsService : ServiceBase
{
    // Дольше не держим: зависшая охрана не должна запереть компьютер. Данные при этом остаются закрытыми.
    const int BootLimit = 15000;
    protected override void OnStart(string[] args)
    {
        RequestAdditionalTime(BootLimit + 5000);
        var ready = new ManualResetEvent(false);
        new Thread(() => Guard.Serve(ready)) { IsBackground = true }.Start();
        ready.WaitOne(BootLimit);
    }
    public PawsService() { CanShutdown = true; }
    protected override void OnStop() { Guard.Unserve(); }
    protected override void OnShutdown() { Guard.Unserve(); }
}

static partial class Guard
{
    static string Now() { return DateTime.Now.ToString("HH:mm:ss.fff"); }

    public static void Serve(ManualResetEvent ready)
    {
        try
        {
            name = "serve"; Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High; Log(Now() + " служба стартует, pid " + Process.GetCurrentProcess().Id);
            // Проверка медленного старта: число миллисекунд в файле рядом с exe, писать туда может только администратор.
            string slow = Path.Combine(Path.GetDirectoryName(Self), "delay.txt"); if (File.Exists(slow)) Thread.Sleep(int.Parse(File.ReadAllText(slow)));
            TgServe(ready);
        }
        catch (Exception e) { try { Log(Now() + " EXCEPTION " + e); } catch { } }
        Environment.Exit(1); // Windows перезапустит службу
    }
    public static void Unserve() { stopping = true; Mounted.Unmount(); CloseHandle(Hold); Log(Now() + " служба остановлена"); }
    static volatile bool stopping;

    // Куда на самом деле ведёт ссылка: чужую с тем же именем за свою не принимаем.
    static string LinkTarget(string p)
    {
        IntPtr h = CreateFile(p, 0x80, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero); if (h == new IntPtr(-1)) return null;
        try
        {
            var b = new byte[16384]; int n; if (!DeviceIoControl(h, 0x900A8, IntPtr.Zero, 0, b, b.Length, out n, IntPtr.Zero)) return null;
            if (BitConverter.ToUInt32(b, 0) != 0xA0000003) return "не junction";
            string s = Encoding.Unicode.GetString(b, 16 + BitConverter.ToUInt16(b, 8), BitConverter.ToUInt16(b, 10));
            return s.StartsWith(@"\??\") ? s.Substring(4) : s;
        }
        finally { CloseHandle(h); }
    }
    [DllImport("kernel32", SetLastError = true)] static extern bool DeviceIoControl(IntPtr h, uint c, IntPtr i, int ni, byte[] o, int no, out int n, IntPtr ov);

    // Обычная программа из автозапуска: что она видит на месте tdata сразу после входа.
    static void BootProbe()
    {
        name = "boot-probe"; string dir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) + @"\Telegram Desktop\tdata";
        Log(Now() + " первая попытка " + Look(dir)); Thread.Sleep(5000); Log(Now() + " через 5 секунд " + Look(dir));
    }
    static string Look(string dir) { try { return "УДАЛОСЬ, записей " + Directory.GetFileSystemEntries(dir).Length; } catch (Exception e) { return e.GetType().Name; } }

    // Цел ли вход: ключ и папка аккаунта. Содержимое не показываем, только начало хеша.
    static void TgState()
    {
        name = "state"; string k = TgReal + @"\key_datas", acc = TgReal + @"\D877F783D5D3EF8C";
        using (var h = System.Security.Cryptography.SHA256.Create())
            Log(Now() + " ключ " + (File.Exists(k) ? BitConverter.ToString(h.ComputeHash(File.ReadAllBytes(k)), 0, 4) : "НЕТ") + ", папка аккаунта: " + (Directory.Exists(acc) ? Directory.GetFiles(acc).Length + " файлов" : "НЕТ") + ", всего " + Directory.GetFiles(TgReal, "*", SearchOption.AllDirectories).Length);
    }

    // Свежая копия хранилища перед опасной проверкой. Старые копии не трогаем.
    static void TgBackupNow()
    {
        name = "backup"; if (Process.GetProcessesByName("Telegram").Length > 0) throw new Exception("Telegram работает, копия была бы неполной");
        string to = Store + @"\backup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"); CopyTree(TgReal, to, IntPtr.Zero);
        Log("копия " + to + ", совпала: " + (Digest(TgReal) == Digest(to)) + ", файлов " + Directory.GetFiles(to, "*", SearchOption.AllDirectories).Length);
    }
}
