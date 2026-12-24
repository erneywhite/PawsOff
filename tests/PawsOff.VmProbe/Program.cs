using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using PawsOff.Core;
using PawsOff.Ipc;

// good <папка> <отчёт> | box <папка> <отчёт> | stranger <папка> <отчёт> | tick <файл> | client <решение> <отчёт> <секунд>
var report = args[0] == "tick" ? args[1] : args[2];
void Log(string text) => File.AppendAllText(report, $"{DateTime.Now:HH:mm:ss.fff} {text}{Environment.NewLine}");
void Try(string what, Func<object?> action)
{
    try { Log($"{what}: да, {action()}"); }
    catch (Exception ex) { Log($"{what}: НЕТ, {ex.GetType().Name} {ex.Message}"); }
}

switch (args[0])
{
    case "good": Good(args[1]); break;
    case "box": Box.Run(args[1], Try); Log("КОНЕЦ"); break;
    case "stranger": Stranger(args[1]); break;
    case "tick": Tick(args[1]); break;
    case "client": await Client(Enum.Parse<UserDecision>(args[1]), int.Parse(args[3])); break;
}

// Обычная работа программы со своими файлами: каждая операция тома хотя бы раз.
void Good(string dir)
{
    string P(string name) => Path.Combine(dir, name);
    Try("чтение", () => File.ReadAllText(P("f1.txt")).Length);
    Try("список", () => Directory.GetFileSystemEntries(dir).Length);
    Try("маска f1*.txt", () => Directory.GetFiles(dir, "f1*.txt").Length);
    Try("нет файла", () => { try { File.ReadAllText(P("nope")); return "открылся?!"; } catch (FileNotFoundException) { return "как положено"; } });
    Try("нет папки", () => { try { File.ReadAllText(P(@"no\nope")); return "открылся?!"; } catch (DirectoryNotFoundException) { return "как положено"; } });
    Try("создать и дописать", () => { File.WriteAllText(P("a.tmp"), "one"); File.AppendAllText(P("a.tmp"), "+two"); return File.ReadAllText(P("a.tmp")) == "one+two" ? "верно" : throw new Exception("не то"); });
    Try("замена переименованием", () => { File.WriteAllText(P("a.txt"), "old"); File.Move(P("a.tmp"), P("a.txt"), true); return File.ReadAllText(P("a.txt")) == "one+two" ? "верно" : throw new Exception("не то"); });
    Try("File.Replace", () => { File.WriteAllText(P("b.txt"), "new"); File.Replace(P("b.txt"), P("a.txt"), P("a.bak")); return File.ReadAllText(P("a.txt")) + "/" + File.ReadAllText(P("a.bak")); });
    Try("перезапись короче", () => { File.WriteAllText(P("a.txt"), "z"); return new FileInfo(P("a.txt")).Length; });
    Try("обрезать", () => { using (var f = File.OpenWrite(P("a.bak"))) f.SetLength(3); return File.ReadAllText(P("a.bak")); });
    Try("атрибуты и время", () =>
    {
        var time = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(P("a.txt"), time);
        File.SetAttributes(P("a.txt"), FileAttributes.Hidden);
        var ok = File.GetLastWriteTimeUtc(P("a.txt")) == time && File.GetAttributes(P("a.txt")).HasFlag(FileAttributes.Hidden);
        File.SetAttributes(P("a.txt"), FileAttributes.Normal);
        return ok ? "верно" : throw new Exception("не то");
    });
    Try("отображение в память", () =>
    {
        File.WriteAllBytes(P("m.bin"), new byte[1 << 20]);
        using (var map = MemoryMappedFile.CreateFromFile(P("m.bin"), FileMode.Open))
        using (var view = map.CreateViewAccessor())
        {
            view.Write(4096, 0x12345678);
            view.Flush();
        }
        return BitConverter.ToInt32(File.ReadAllBytes(P("m.bin")), 4096) == 0x12345678 ? "верно" : throw new Exception("не то");
    });
    Try("папки", () =>
    {
        Directory.CreateDirectory(P(@"d\e"));
        File.WriteAllText(P(@"d\e\x.txt"), "x");
        try { Directory.Delete(P("d")); throw new Exception("непустая удалилась"); } catch (IOException) { }
        Directory.Move(P("d"), P("d2"));
        var count = Directory.GetFiles(P("d2"), "*", SearchOption.AllDirectories).Length;
        Directory.Delete(P("d2"), true);
        return count == 1 && !Directory.Exists(P("d2")) ? "верно" : throw new Exception("не то");
    });
    Try("удаление при закрытии", () => { new FileStream(P("t"), FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose).Dispose(); return File.Exists(P("t")) ? throw new Exception("остался") : "верно"; });
    Try("много файлов", () =>
    {
        Directory.CreateDirectory(P("many"));
        for (var i = 0; i < 1500; i++) File.WriteAllText(P($@"many\файл с длинным именем номер {i}.txt"), "x");
        var count = Directory.GetFiles(P("many")).Distinct().Count();
        Directory.Delete(P("many"), true);
        return count == 1500 ? "верно" : throw new Exception("видно " + count);
    });
    Try("восемь потоков", () =>
    {
        Parallel.For(0, 8, n =>
        {
            for (var i = 0; i < 100; i++)
            {
                File.WriteAllText(P($"p{n}.txt"), n + ":" + i);
                if (File.ReadAllText(P($"p{n}.txt")) != n + ":" + i) throw new Exception("не то");
            }
            File.Delete(P($"p{n}.txt"));
        });
        return "верно";
    });
    foreach (var name in new[] { "a.txt", "a.bak", "m.bin" }) File.Delete(P(name));
    var watch = Stopwatch.StartNew();
    for (var i = 0; i < 500; i++) File.ReadAllText(P("f1.txt"));
    Log($"чтение маленького файла: {watch.ElapsedMilliseconds / 500.0} мс");
    Log("КОНЕЦ");
}

// Посторонняя программа с потомком. Тестовые файлы содержат только слово-метку.
void Stranger(string dir)
{
    Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["tick", report + ".child"]) { UseShellExecute = false });
    new Thread(() => Tick(report + ".self")) { IsBackground = true }.Start();
    Thread.Sleep(700);
    var read = 0;
    for (var i = 0; i < 40; i++)
    {
        try { File.ReadAllText(Path.Combine(dir, $"f{i}.txt")); read++; } catch (Exception) { }
    }

    Log($"прочитано {read} из 40");
    Thread.Sleep(60_000);
}

void Tick(string file)
{
    var end = DateTime.Now.AddMinutes(3);
    while (DateTime.Now < end)
    {
        File.AppendAllText(file, ".");
        Thread.Sleep(50);
    }
}

// Вместо окна: ждёт событие с заморозкой и отправляет решение.
async Task Client(UserDecision decision, int seconds)
{
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
    try
    {
        await using var client = await PipeClient.ConnectAsync(PipeNames.Default, true, ct: stop.Token);
        await client.SendAsync(new GetSnapshot(), stop.Token);
        var sent = false;
        while (await client.ReadAsync(stop.Token) is { } message)
        {
            switch (message)
            {
                case Snapshot s:
                    Log("охрана: " + string.Join("; ", s.Programs.Select(p => $"{p.Id} {p.Status} {p.Problem}")));
                    break;
                case EventChanged { Event: var e } when e.Time > DateTimeOffset.Now.AddMinutes(-1):
                    Log($"событие: {e.Process.ImagePath}, {e.Process.Publisher ?? "без подписи"}, {e.Reason}, попыток {e.Attempts}, файлов {e.Files.Count}, "
                        + $"заморожен {e.Frozen}, завершён {e.ProcessGone}, решение {e.Decision}, родители: {string.Join(" <- ", e.Ancestry.Select(a => Path.GetFileName(a.ImagePath) + " (" + (a.Publisher ?? "без подписи") + ")"))}");
                    if (e.NeedsAlert && !sent)
                    {
                        sent = true;
                        await Task.Delay(2500);
                        await client.SendAsync(new Decide(1, e.Id, decision), stop.Token);
                    }
                    break;
                case DecisionResult r:
                    Log($"ответ на {decision}: {r.Success} {r.Message}");
                    break;
            }
        }
    }
    catch (OperationCanceledException) { }
    catch (Exception ex) { Log(ex.ToString()); }
    Log("КОНЕЦ");
}
