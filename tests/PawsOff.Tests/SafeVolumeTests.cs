using System.Runtime.InteropServices;
using System.Security.Principal;
using PawsOff.Core;
using PawsOff.Core.Safe;
using PawsOff.Protection;
using FspFileInfo = Fsp.Interop.FileInfo;

namespace PawsOff.Tests;

/// <summary>
/// Том сейфа без WinFsp: зовём то же, что звал бы драйвер, в том же порядке. Монтирование, кэш Windows и настоящие
/// программы так не проверить, это делается в виртуальной машине.
/// </summary>
public sealed class SafeVolumeTests : IDisposable
{
    private const int Ok = 0, Denied = unchecked((int)0xC0000022), NotFound = unchecked((int)0xC0000034), Exists = unchecked((int)0xC0000035),
        BadPath = unchecked((int)0xC000003A), NotEmpty = unchecked((int)0xC0000101);
    private const uint Read = 1, ReadWrite = 3, FolderOption = 1, DeleteFlag = 1;
    private const int Word = 100, Thief = 666;
    private readonly string _folder = Directory.CreateTempSubdirectory("pawsoff-volume").FullName, _root, _phrase = RecoveryKey.Create();
    private readonly SafeVolume _volume;
    private readonly HashSet<int> _allowed = [Word];
    private int _caller = Word;

    public SafeVolumeTests()
    {
        _root = Path.Combine(_folder, "данные");
        SafeStore.Create(_root, _phrase).Dispose();
        var note = Path.Combine(_folder, "sign.txt");
        File.WriteAllText(note, "вывеска");
        _volume = new(_root, WindowsIdentity.GetCurrent().User!.Value, (pid, _, _) => _allowed.Contains(pid),
            state => state == SafeState.Open ? new Dictionary<string, string>() : new Dictionary<string, string> { ["Открыть.txt"] = note })
        {
            Caller = () => _caller, IdleWrite = TimeSpan.FromMilliseconds(300), IdleRead = TimeSpan.FromMilliseconds(300),
        };
        Unlock();
    }

    private void Unlock() => _volume.Unlock(SafeStore.Open(_root, _phrase)!);

    public void Dispose()
    {
        _volume.Drop();
        Directory.Delete(_folder, recursive: true);
    }

    private int Create(string name, out object desc, bool folder = false) =>
        _volume.Create(name, folder ? FolderOption : 0, ReadWrite, 0, null!, 0, out _, out desc, out _, out _);

    private int Open(string name, uint access, out object desc) => _volume.Open(name, 0, access, out _, out desc, out _, out _);

    private int Write(object desc, ulong at, params byte[] bytes)
    {
        var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            return _volume.Write(null!, desc, pin.AddrOfPinnedObject(), at, (uint)bytes.Length, false, false, out _, out _);
        }
        finally
        {
            pin.Free();
        }
    }

    private byte[] ReadAll(object desc)
    {
        Assert.Equal(Ok, _volume.GetFileInfo(null!, desc, out var info));
        var bytes = new byte[info.FileSize];
        var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            for (uint done = 0, got; done < bytes.Length; done += got)
                Assert.Equal(Ok, _volume.Read(null!, desc, pin.AddrOfPinnedObject() + (int)done, done, (uint)bytes.Length - done, out got));
        }
        finally
        {
            pin.Free();
        }

        return bytes;
    }

    private void Close(object desc, bool delete = false)
    {
        _volume.Cleanup(null!, desc, null!, delete ? DeleteFlag : 0);
        _volume.Close(null!, desc);
    }

    private void Put(string name, params byte[] bytes)
    {
        Assert.Equal(Ok, Create(name, out var file));
        Assert.Equal(Ok, Write(file, 0, bytes));
        Close(file);
    }

    private byte[] Get(string name)
    {
        Assert.Equal(Ok, Open(name, Read, out var file));
        var bytes = ReadAll(file);
        Close(file);
        return bytes;
    }

    private string[] List(string name)
    {
        Assert.Equal(Ok, Open(name, Read, out var folder));
        var names = new List<string>();
        object context = null!;
        while (_volume.ReadDirectoryEntry(null!, folder, null!, null!, ref context, out var entry, out FspFileInfo _))
            names.Add(entry);
        Close(folder);
        return [.. names.Where(n => n is not ("." or "..")).Order()];
    }

    private SafeState TickUntilClosed(double seconds)
    {
        var until = Environment.TickCount64 + (long)(seconds * 1000);
        while (_volume.Tick(TimeSpan.Zero) != SafeState.Closed && Environment.TickCount64 < until)
            Thread.Sleep(20);
        return _volume.State;
    }

    [Fact]
    public void Files_live_through_locking()
    {
        Assert.Equal(Ok, Create(@"\Папка", out var folder, folder: true));
        Close(folder);
        var big = new byte[100_000];
        new Random(1).NextBytes(big);
        Put(@"\Папка\a.bin", big);
        Assert.Equal(Exists, Create(@"\Папка\A.BIN", out _));
        Assert.Equal(BadPath, Create(@"\нет\a.bin", out _));
        Assert.Equal(NotFound, Open(@"\Папка\b.bin", Read, out _));

        _volume.Lock();
        Assert.Equal(SafeState.Closed, TickUntilClosed(5));
        Assert.Equal(["Открыть.txt"], List(@"\"));
        Assert.Equal(Denied, Open(@"\Папка\a.bin", Read, out _));
        Assert.Equal(Denied, Create(@"\new.txt", out _));

        Unlock();
        Assert.Equal(["Папка"], List(@"\"));
        Assert.Equal(big, Get(@"\Папка\a.bin"));
    }

    [Fact]
    public void Stranger_gets_nothing_from_an_open_safe()
    {
        Put(@"\a.txt", 1, 2, 3);
        _caller = Thief;
        Assert.Equal(Denied, Open(@"\a.txt", Read, out _));
        Assert.Equal(Denied, Open(@"\", Read, out _));
        Assert.Equal(Denied, Create(@"\b.txt", out _));
        byte[] rights = null!;
        Assert.Equal(Denied, _volume.GetSecurityByName(@"\a.txt", out _, ref rights));
        _caller = Word;
        Assert.Equal(["a.txt"], List(@"\"));
    }

    [Fact]
    public void Rename_and_delete_follow_the_rules_of_windows()
    {
        Assert.Equal(Ok, Create(@"\п", out var folder, folder: true));
        Put(@"\п\1.txt", 1);
        Put(@"\2.txt", 2);
        Assert.Equal(NotEmpty, _volume.SetDelete(null!, folder, null!, true));

        Assert.Equal(Ok, Open(@"\2.txt", ReadWrite, out var file));
        Assert.Equal(Exists, _volume.Rename(null!, file, @"\2.txt", @"\п\1.txt", false));
        Assert.Equal(Ok, Open(@"\п\1.txt", Read, out var held));
        // Файл, который кто-то держит, заменить нельзя.
        Assert.Equal(Denied, _volume.Rename(null!, file, @"\2.txt", @"\п\1.txt", true));
        Close(held);
        Assert.Equal(Ok, _volume.Rename(null!, file, @"\2.txt", @"\п\1.txt", true));
        Assert.Equal(Ok, _volume.Rename(null!, folder, @"\п", @"\р", false));
        // Открытый файл уехал вместе с папкой, и пишем мы в него же.
        Assert.Equal(Ok, Write(file, 1, 9));
        Close(file);
        Assert.Equal([2, 9], Get(@"\р\1.txt"));

        Assert.Equal(Ok, Open(@"\р\1.txt", ReadWrite, out file));
        Close(file, delete: true);
        Assert.Empty(List(@"\р"));
        Assert.Equal(Ok, _volume.SetDelete(null!, folder, null!, true));
        Close(folder, delete: true);
        Assert.Empty(List(@"\"));
    }

    [Fact]
    public void Closing_waits_for_the_writer_and_lets_only_him_in()
    {
        Assert.Equal(Ok, Create(@"\a.txt", out var file));
        _allowed.Add(Thief);
        _volume.Lock();
        _caller = Thief;
        Assert.Equal(Denied, Create(@"\чужой.txt", out _));
        _caller = Word;
        // Пишет дольше предела: каждая запись отсчёт начинает заново.
        for (var i = 0; i < 8; i++)
        {
            Assert.Equal(Ok, Write(file, (ulong)i, (byte)i));
            Assert.Equal(SafeState.Closing, _volume.Tick(TimeSpan.Zero));
            Thread.Sleep(80);
        }

        Put(@"\второй.txt", 5);
        Close(file);
        Assert.Equal(SafeState.Closed, TickUntilClosed(5));
        Unlock();
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7], Get(@"\a.txt"));
        Assert.Equal([5], Get(@"\второй.txt"));
    }

    [Fact]
    public void Idle_document_does_not_keep_the_safe_open_and_can_be_saved_later()
    {
        Put(@"\a.txt", 1, 2, 3);
        Assert.Equal(Ok, Open(@"\a.txt", ReadWrite, out var document));
        Assert.Equal(Ok, Open(@"\a.txt", Read, out var player));
        Assert.Equal([1, 2, 3], ReadAll(player));
        _volume.Lock();
        Assert.Equal(SafeState.Closing, _volume.Tick(TimeSpan.Zero));
        Assert.Equal(SafeState.Closed, TickUntilClosed(5));
        Assert.Throws<ObjectDisposedException>(() => Write(document, 0, 7));
        Assert.Throws<ObjectDisposedException>(() => ReadAll(player));

        Unlock();
        Assert.Equal(Ok, Write(document, 0, 7));
        Assert.Equal([7, 2, 3], ReadAll(player));
        Close(document);
        Close(player);
        Assert.Equal([7, 2, 3], Get(@"\a.txt"));
        Assert.False(_volume.TakeLost());
    }

    [Fact]
    public void Failed_open_does_not_hold_the_safe()
    {
        Put(@"\a.txt", 1);
        File.Delete(Directory.EnumerateFiles(Path.Combine(_root, "d"), "*.c9r", SearchOption.AllDirectories)
            .Single(f => !Path.GetFileName(f).StartsWith("dirid", StringComparison.Ordinal)));
        Assert.ThrowsAny<IOException>(() => Open(@"\a.txt", Read, out _));
        _volume.Lock();
        Assert.Equal(SafeState.Closed, TickUntilClosed(5));
    }

    [Fact]
    public void Edit_in_place_marks_the_file_before_the_first_write()
    {
        Put(@"\a.txt", 1, 2, 3);
        var data = Directory.EnumerateFiles(Path.Combine(_root, "d"), "*.c9r", SearchOption.AllDirectories).MaxBy(f => new FileInfo(f).Length)!;
        // Отсчёт, как после перезагрузки: новый описатель и старое время.
        _volume.Lock();
        TickUntilClosed(5);
        Unlock();
        Thread.Sleep(50);
        var before = DateTime.UtcNow;
        Assert.Equal(Ok, Open(@"\a.txt", ReadWrite, out var file));
        Assert.Equal(Ok, Write(file, 0, 9));
        using (var handle = Native.CreateFile(data, Native.ReadAttributes, Native.ShareAll, 0, Native.OpenExisting, 0, 0))
        {
            Native.GetBasicInfo(handle, 0, out var info, 40);
            Assert.True(DateTime.FromFileTimeUtc((long)info.Changed) >= before);
        }

        Close(file);
    }
}
