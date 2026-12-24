namespace PawsOff.Core.Catalog;

/// <param name="Drives">Имя диска и какая доля его папок пройдена.</param>
/// <param name="Folder">Где ищем прямо сейчас.</param>
public sealed record SweepState(IReadOnlyList<(string Name, double Part)> Drives, string Folder);

/// <summary>
/// Обходит все диски по очереди. Делает это окно, а не служба: от имени человека видно ровно то,
/// что увидит запущенный им вор, а в чужие профили хода нет.
/// </summary>
public static class DiskSweep
{
    public static Task<DiskFindings> RunAsync(IReadOnlyCollection<string> skip, IProgress<SweepState> progress, CancellationToken ct) => Task.Run(() =>
    {
        var drives = DriveInfo.GetDrives().Where(d => d is { DriveType: DriveType.Fixed or DriveType.Removable, IsReady: true })
            .Select(d => d.Name.TrimEnd('\\')).ToArray();
        return Run(drives, new DiskSearch(new PhysicalFileSystem(), ProgramCatalog.Load(), new PhysicalFileHead()),
            [.. skip, Environment.GetFolderPath(Environment.SpecialFolder.Windows)], progress, ct);
    }, ct);

    public static DiskFindings Run(
        IReadOnlyList<string> drives, DiskSearch search, IReadOnlyCollection<string> skip, IProgress<SweepState>? progress, CancellationToken ct)
    {
        var parts = new double[drives.Count];
        void Tell(string folder) => progress?.Report(new([.. drives.Select((d, i) => (d, parts[i]))], folder));

        Tell("");
        List<(CatalogEntry, string)> copies = [];
        List<FoundKey> keys = [];
        for (var i = 0; i < drives.Count; i++)
        {
            var drive = i;
            var found = search.Run([drives[i]], skip, new Step(s =>
            {
                parts[drive] = s.Part;
                Tell(s.Folder);
            }), ct);
            copies.AddRange(found.Copies);
            keys.AddRange(found.Keys);
        }

        return new(copies, keys);
    }

    // Progress<T> разбросал бы сообщения по потокам, и они пришли бы не по порядку.
    private sealed class Step(Action<DiskStep> tell) : IProgress<DiskStep>
    {
        public void Report(DiskStep value) => tell(value);
    }
}
