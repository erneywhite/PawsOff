using PawsOff.Core;

namespace PawsOff.Tests;

internal sealed class FakeTime : TimeProvider
{
    private long _ticks = 1;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _ticks;
    public override DateTimeOffset GetUtcNow() => Samples.Start.AddTicks(_ticks) + Shift;
    /// <summary>Часы перевели, а времени прошло столько же.</summary>
    public TimeSpan Shift { get; set; }
    public void Advance(double seconds) => _ticks += (long)(seconds * TimeSpan.TicksPerSecond);
}

internal sealed class TempFolder : IDisposable
{
    public string Path { get; } =
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PawsOff-tests-" + Guid.NewGuid().ToString("N"));

    public TempFolder() => Directory.CreateDirectory(Path);

    public string File(string name) => System.IO.Path.Combine(Path, name);

    // Антивирус дочитывает только что запущенный exe и мешает его удалить.
    public void Dispose()
    {
        for (var i = 0; ; i++)
        {
            try
            {
                Directory.Delete(Path, recursive: true);
                return;
            }
            catch (Exception ex) when (i < 20 && ex is (IOException or UnauthorizedAccessException))
            {
                Thread.Sleep(100);
            }
        }
    }
}

internal static class Samples
{
    public static readonly DateTimeOffset Start = new(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);

    public static ProcessInfo Process(int pid = 100, int startSecond = 0) =>
        new(pid, Start.AddSeconds(startSecond), @"C:\Users\demo\Downloads\thief.exe", null);

    public static DenialAttempt Attempt(
        ProcessInfo? process = null, string file = @"C:\data\key_datas", string program = "telegram",
        bool frozen = true, int second = 0) =>
        new(Start.AddSeconds(second), process ?? Process(), program, file, Start, [], frozen, []);

    public static DenialEvent Event(bool frozen = true, int pid = 100) =>
        new DenialAggregator().Add(Attempt(Process(pid), frozen: frozen)).Event;
}
