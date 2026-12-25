using PawsOff.App;

namespace PawsOff.Tests;

public sealed class SafeRescueTests
{
    private const int Block = SafeRescue.Block, Bad = unchecked((int)0x80070017);

    private static (long Read, long End, byte[] Saved) Collect(byte[] file, int error, params int[] broken)
    {
        var saved = new byte[file.Length];
        var (read, end) = new SafeRescue().Collect((at, buffer) =>
        {
            if (broken.Contains((int)(at / Block)))
                throw new IOException("", error);
            // По кусочкам: система не обязана отдавать всё сразу.
            var size = Math.Min(Math.Min(buffer.Length, 10_000), file.Length - (int)at);
            file.AsSpan((int)at, size).CopyTo(buffer);
            return size;
        }, file.Length, (at, data) => data.CopyTo(saved.AsSpan((int)at)));
        return (read, end, saved);
    }

    [Fact]
    public void Everything_but_the_damaged_blocks_is_saved_in_place()
    {
        var file = new byte[4 * Block + 100];
        new Random(1).NextBytes(file);
        var (read, end, saved) = Collect(file, Bad, 1);
        Assert.Equal((3L * Block + 100, file.Length), (read, end));
        Assert.True(saved.AsSpan(Block, Block).IndexOfAnyExcept((byte)0) < 0);
        file.AsSpan(Block, Block).Clear();
        Assert.Equal(file, saved);

        // Потерянный хвост отрезаем.
        (read, end, _) = Collect(file, Bad, 3, 4);
        Assert.Equal((3L * Block, 3L * Block), (read, end));
        (read, end, _) = Collect(file, Bad, 0, 1, 2, 3, 4);
        Assert.Equal((0L, 0L), (read, end));
    }

    [Fact]
    public void Real_file_is_copied_whole()
    {
        var folder = Directory.CreateTempSubdirectory("PawsOffRescue").FullName;
        var file = Path.Combine(folder, "a.bin");
        var data = new byte[5 * Block + 4321];
        new Random(2).NextBytes(data);
        File.WriteAllBytes(file, data);
        var result = new SafeRescue().Run(file, "спасённое");
        Assert.Equal(new(SafeRescueState.Saved, Path.Combine(folder, "a (спасённое).bin"), data.Length, data.Length), result);
        Assert.Equal(data, File.ReadAllBytes(result.Copy!));
        Directory.Delete(folder, true);
    }

    [Fact]
    public void Locked_safe_is_not_taken_for_damage() =>
        Assert.Throws<IOException>(() => Collect(new byte[Block], unchecked((int)0x80070005), 0));

    [Fact]
    public void Readable_file_is_never_deleted()
    {
        var file = Path.GetTempFileName();
        File.WriteAllText(file, "цел");
        Assert.False(new SafeRescue().Delete(file));
        Assert.True(File.Exists(file));
        File.Delete(file);
        Assert.True(new SafeRescue().Delete(file));
    }
}
