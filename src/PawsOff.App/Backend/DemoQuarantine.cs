using PawsOff.Core;

namespace PawsOff.App.Backend;

/// <summary>Карантин понарошку: PIN настоящий, файлов нет.</summary>
public sealed class DemoQuarantine(AccessGate access) : IQuarantineClient
{
    private IReadOnlyList<QuarantinedFile> _files = Samples(DateTimeOffset.Now);

    public event Action<IReadOnlyList<QuarantinedFile>?>? QuarantineChanged;

    public static IReadOnlyList<QuarantinedFile> Samples(DateTimeOffset now) =>
    [
        new("a", @"C:\Users\demo\Downloads\mod_manager.exe", "5C1E09A7B2446F0D91E3A8C75B60D2F4187E93CA0B5D6F21C4A978E3506BD3F2", now.AddHours(-1), 4_404_019, false),
        new("b", @"C:\Users\demo\AppData\Local\Temp\crack_setup.exe", "A8F07D315E92C46B0D83F1A65C2E97B4603DF1C85A7E492B16D0C3F8957AE46B", now.AddDays(-2), 12_373_196, false),
        new("c", @"C:\Users\demo\Tools\save_sync.exe", "17D4B60E93FA2C587E01A9C36D85F24B70EC1D39A46F825BC093E7D158A2F64C", now.AddDays(-9), 881_664, true),
    ];

    public void Start() => QuarantineChanged?.Invoke(_files);

    private QuarantineResult Set(IEnumerable<QuarantinedFile> files, string? path = null)
    {
        _files = [.. files];
        QuarantineChanged?.Invoke(_files);
        return new(new(PinOutcome.Ok), new(null, path));
    }

    public Task<QuarantineResult> ReturnFileAsync(string pin, string id, string? folder, bool calm) => Task.Run(() =>
    {
        var result = access.Check(pin);
        if (result.Outcome != PinOutcome.Ok)
            return new QuarantineResult(result);
        var file = _files.First(f => f.Id == id);
        var path = folder is null ? file.Path : System.IO.Path.Combine(folder, System.IO.Path.GetFileName(file.Path));
        return Set(calm ? _files.Select(f => f.Id == id ? f with { Path = path, Returned = true } : f) : _files.Where(f => f.Id != id), path);
    });

    public Task<QuarantineResult> DeleteFileAsync(string id) => Task.FromResult(Set(_files.Where(f => f.Id != id)));
}
