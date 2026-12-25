using System.Diagnostics;
using PawsOff.App;

namespace PawsOff.Tests;

public sealed class SafeMoverTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("PawsOffMove").FullName;
    private readonly string _from, _safe;

    public SafeMoverTests()
    {
        _from = Directory.CreateDirectory(Path.Combine(_root, "откуда")).FullName;
        _safe = Directory.CreateDirectory(Path.Combine(_root, "сейф")).FullName;
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    private string Put(string name, int size = 100)
    {
        var path = Path.Combine(_from, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var data = new byte[size];
        new Random(size).NextBytes(data);
        File.WriteAllBytes(path, data);
        return path;
    }

    [Fact]
    public void Folder_moves_whole_and_leaves_nothing_behind()
    {
        var big = Put(@"папка\большой.bin", 3_000_001);
        var data = File.ReadAllBytes(big);
        var when = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(big, when);
        File.SetAttributes(big, FileAttributes.ReadOnly);
        Put(@"папка\внутри\пустой", 0);
        Directory.CreateDirectory(Path.Combine(_from, "папка", "пустая"));

        var folder = Path.Combine(_from, "папка");
        var mover = new SafeMover(_safe);
        var result = mover.Run([folder]);
        Assert.Equal((2, SafeMoveStop.None), (result.Files, result.Stop));
        Assert.Empty(result.Problems);
        Assert.Equal([folder], result.Gone);
        Assert.False(Directory.Exists(folder));
        Assert.Equal(2 * 3_000_001, mover.Passed);
        var copy = Path.Combine(_safe, "папка", "большой.bin");
        Assert.Equal(data, File.ReadAllBytes(copy));
        Assert.Equal(when, File.GetLastWriteTimeUtc(copy));
        Assert.True(File.GetAttributes(copy).HasFlag(FileAttributes.ReadOnly));
        Assert.True(Directory.Exists(Path.Combine(_safe, "папка", "пустая")));
        Assert.True(File.Exists(Path.Combine(_safe, "папка", "внутри", "пустой")));
    }

    [Fact]
    public void Same_name_never_overwrites()
    {
        File.WriteAllText(Path.Combine(_safe, "a.txt"), "старый");
        File.WriteAllText(Put("a.txt"), "новый");
        Assert.Empty(new SafeMover(_safe).Run([Path.Combine(_from, "a.txt")]).Problems);
        Assert.Equal("старый", File.ReadAllText(Path.Combine(_safe, "a.txt")));
        Assert.Equal("новый", File.ReadAllText(Path.Combine(_safe, "a (2).txt")));
    }

    [Fact]
    public void What_cannot_be_moved_safely_stays_and_has_no_copy()
    {
        string busy = Put(@"п\занят.txt"), twin = Put(@"п\двойник.txt"), stream = Put(@"п\потоки.txt"), small = Put(@"п\скачан.txt"), good = Put(@"п\обычный.txt");
        Run("cmd", $"/c mklink /H \"{twin}2\" \"{twin}\"");
        File.WriteAllBytes(stream + ":важное", new byte[10_000]);
        File.WriteAllText(small + ":Zone.Identifier", "[ZoneTransfer]");
        var outside = Directory.CreateDirectory(Path.Combine(_root, "чужая")).FullName;
        File.WriteAllText(Path.Combine(outside, "цел.txt"), "1");
        var link = Path.Combine(_from, "п", "ссылка");
        Run("cmd", $"/c mklink /J \"{link}\" \"{outside}\"");

        SafeMoveResult result;
        // Кто-то читает файл, но удалить его не даёт.
        using (File.Open(busy, FileMode.Open, FileAccess.Read, FileShare.Read))
            result = new SafeMover(_safe).Run([Path.Combine(_from, "п")]);
        Assert.Equal(
            new[] { (busy, SafeMoveTrouble.Busy), (twin, SafeMoveTrouble.Twin), (twin + "2", SafeMoveTrouble.Twin), (stream, SafeMoveTrouble.Streams), (link, SafeMoveTrouble.Link) }.Order(),
            result.Problems.Select(p => (p.Path, p.Kind)).Order());
        Assert.Equal(2, result.Files);
        Assert.Empty(result.Gone);
        Assert.False(File.Exists(good) || File.Exists(small));
        Assert.Equal(["обычный.txt", "скачан.txt"], Directory.GetFiles(Path.Combine(_safe, "п")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.True(File.Exists(Path.Combine(outside, "цел.txt")));
        Directory.Delete(link);
    }

    [Fact]
    public void Original_is_kept_when_the_copy_differs()
    {
        var file = Put("a.bin", 200_000);
        var other = (byte)(File.ReadAllBytes(file)[150_000] ^ 1);
        var mover = new SafeMover(_safe)
        {
            Copied = copy =>
            {
                using var stream = File.OpenWrite(copy);
                stream.Position = 150_000;
                stream.WriteByte(other);
            },
        };
        Assert.Equal([new(file, SafeMoveTrouble.Mismatch)], mover.Run([file]).Problems);
        Assert.True(File.Exists(file));
        Assert.Empty(Directory.GetFileSystemEntries(_safe));
    }

    [Fact]
    public void Way_back_goes_on_after_a_break()
    {
        var folder = Path.GetDirectoryName(Put("дерево\\a.txt", 100))!;
        Put("дерево\\внутри\\b.txt", 300_000);
        Put("дерево\\c.txt", 50);
        var there = Path.Combine(_safe, "дерево");
        Directory.CreateDirectory(there);
        // a: копия готова, исходник удалить не успели. c: имя занято чужим. И хвост оборванной копии.
        File.Copy(Path.Combine(folder, "a.txt"), Path.Combine(there, "a.txt"));
        File.WriteAllText(Path.Combine(there, "c.txt"), "чужой");
        File.WriteAllText(Path.Combine(there, SafeMover.Part), "огрызок");

        var result = new SafeMover(_safe, back: true).Run([folder]);
        Assert.Equal((3, SafeMoveStop.None), (result.Files, result.Stop));
        Assert.Empty(result.Problems);
        Assert.False(Directory.Exists(folder));
        Assert.Equal(["a.txt", "c (2).txt", "c.txt", "внутри"], Directory.GetFileSystemEntries(there).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal("чужой", File.ReadAllText(Path.Combine(there, "c.txt")));
        Assert.Equal(300_000, new FileInfo(Path.Combine(there, "внутри", "b.txt")).Length);
    }

    [Fact]
    public void Erased_safe_leaves_only_what_is_not_ours()
    {
        var root = Path.Combine(_safe, "сейф");
        using (var store = PawsOff.Core.Safe.SafeStore.Create(root, "ключ"))
            File.SetAttributes(store.DiskOf(store.CreateFolder("папка")), FileAttributes.ReadOnly);
        File.WriteAllText(Path.Combine(root, "чужое.txt"), "");
        PawsOff.Core.Safe.SafeStore.Erase(root);
        Assert.Equal(["чужое.txt"], Directory.GetFileSystemEntries(root).Select(Path.GetFileName));
        File.Delete(Path.Combine(root, "чужое.txt"));
        PawsOff.Core.Safe.SafeStore.Erase(root);
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public void Way_back_never_shows_an_unchecked_copy()
    {
        var file = Put("a.bin", 1000);
        var result = new SafeMover(_safe, back: true)
        {
            Copied = copy =>
            {
                Assert.Equal(SafeMover.Part, Path.GetFileName(copy));
                File.WriteAllText(copy, "не то");
            },
        }.Run([file]);
        Assert.Equal([new(file, SafeMoveTrouble.Mismatch)], result.Problems);
        Assert.True(File.Exists(file));
        Assert.Empty(Directory.GetFileSystemEntries(_safe));
    }

    [Fact]
    public void Stopping_and_a_closed_safe_leave_the_originals()
    {
        var file = Put("a.txt");
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Equal(SafeMoveStop.Asked, new SafeMover(_safe).Run([file], stop.Token).Stop);
        // Сейф закрылся: папки, куда писали, больше нет.
        Assert.Equal(SafeMoveStop.Safe, new SafeMover(Path.Combine(_root, "нет")).Run([file]).Stop);
        Assert.True(File.Exists(file));
        Assert.Empty(Directory.GetFileSystemEntries(_safe));
    }

    [Fact]
    public void System_folders_and_the_safe_itself_are_refused()
    {
        string[] own = [@"D:\Файлы сейфа"];
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var bad in new[] { @"C:\", @"C:\Windows\notepad.exe", @"C:\Program Files", @"D:\Файлы сейфа\d", @"D:\", @"C:\Users", profile, Path.Combine(profile, "AppData"),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "a.txt" })
            Assert.Equal(SafeMoveTrouble.System, SafeMover.Refusal(bad, own));
        Assert.Null(SafeMover.Refusal(Path.Combine(profile, "Downloads", "a.txt"), own));
        Assert.Null(SafeMover.Refusal(@"D:\Файлы сейфа 2", own));
    }

    private static void Run(string exe, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(exe, arguments) { CreateNoWindow = true, UseShellExecute = false })!;
        process.WaitForExit();
    }
}
