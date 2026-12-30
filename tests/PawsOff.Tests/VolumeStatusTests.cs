using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using PawsOff.Core;
using PawsOff.Protection;

namespace PawsOff.Tests;

public class VolumeStatusTests
{
    // Без этого OBS не запускался: он создаёт папку, которая уже есть.
    [Theory]
    [InlineData(80u, 0xC0000035)]
    [InlineData(39u, 0xC000007F)]
    [InlineData(225u, 0xC0000906)]
    [InlineData(303u, 0xC0000056)]
    public void Codes_unknown_to_winfsp_get_a_real_status(uint error, uint status) => Assert.Equal(unchecked((int)status), GuardedVolume.Status(error));

    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    private static extern int GetShortPathName(string path, StringBuilder buffer, int size);

    [Fact]
    public void Only_the_login_is_closed_when_the_folder_is_shared()
    {
        using var folder = new TempFolder();
        var root = folder.File("v");
        Directory.CreateDirectory(Path.Combine(root, "publisher.tool"));
        foreach (var name in new[] { "state.vscdb", "state.vscdb.backup", "storage.json", @"publisher.tool\tool.exe" })
            File.WriteAllText(Path.Combine(root, name), name);
        var rules = new VaultConfig { Id = "", Name = "", Exe = "", RealPath = "", ViewPath = "", UserSid = "", Secrets = ["state.vscdb*"] };
        var asked = new List<string>();
        var volume = new GuardedVolume(root, null, (_, file, _) => { asked.Add(file); return false; }, secret: rules.IsSecret);
        const int ok = 0, denied = unchecked((int)0xC0000022);
        const uint read = 0x1, write = 0x2;
        int Open(string name, uint access = read)
        {
            var status = volume.Open(name, 0, access, out _, out var desc, out _, out _);
            if (status == ok)
                volume.Close(null!, desc);
            return status;
        }

        Assert.Equal((ok, ok, ok), (Open(@"\"), Open(@"\storage.json", write), Open(@"\publisher.tool\tool.exe")));
        Assert.Empty(asked);
        Assert.Equal((denied, denied, denied), (Open(@"\state.vscdb"), Open(@"\STATE.VSCDB", write), Open(@"\state.vscdb.backup")));
        Assert.Equal(denied, volume.Create(@"\state.vscdb-journal", 0, write, 0, null!, 0, out _, out _, out _, out _));

        // Короткие имена бывают не на каждом диске.
        var buffer = new StringBuilder(500);
        if (GetShortPathName(Path.Combine(root, "state.vscdb"), buffer, buffer.Capacity) > 0 && Path.GetFileName(buffer.ToString()) is var brief && brief != "state.vscdb")
        {
            Assert.Equal(denied, Open(@"\" + brief));
            Assert.Equal(denied, volume.Rename(null!, null!, @"\storage.json", @"\" + brief, true));
        }

        Assert.Equal(denied, volume.Rename(null!, null!, @"\storage.json", @"\state.vscdb", true));
        Assert.Equal("state.vscdb", File.ReadAllText(Path.Combine(root, "state.vscdb")));
        Assert.Equal(ok, volume.Rename(null!, null!, @"\storage.json", @"\other.json", false));
    }

    [Fact]
    public void Program_inside_a_guarded_folder_has_its_usual_path()
    {
        const string device = @"\Device\Volume{11111111-0000-0000-0000-000000000000}";
        ModuleCheck.Volumes["known-test"] = new(device, @"C:\real", @"C:\Users\demo\view");
        try
        {
            Assert.Equal(@"C:\Users\demo\view\A\B.EXE", ModuleCheck.UsualPath(device.ToUpperInvariant() + @"\A\B.EXE"));
            Assert.Equal(device + @"0\B.EXE", ModuleCheck.UsualPath(device + @"0\B.EXE"));
            Assert.Equal(@"C:\x.exe", ModuleCheck.UsualPath(@"C:\x.exe"));
        }
        finally
        {
            ModuleCheck.Volumes.TryRemove("known-test", out _);
        }
    }

    [Theory]
    [InlineData("rem", false, true)]
    [InlineData("rem --type=utility", false, false)]
    [InlineData("rem --type=utility", true, true)]
    public void Child_process_answers_for_the_main_one(string comment, bool hasParent, bool passes)
    {
        var exe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var child = $"\"{exe}\" /c \"ping -n 20 127.0.0.1 & {comment}\"";
        using var process = Process.Start(new ProcessStartInfo(exe, hasParent ? $"/s /c \"{child} & rem\"" : child[(exe.Length + 3)..]) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        try
        {
            var pid = process.Id;
            if (hasParent)
                Assert.True(SpinWait.SpinUntil(() => (pid = Processes.Parents().FirstOrDefault(p => p.Value == process.Id && Processes.Describe(p.Key)?.ImagePath.EndsWith("cmd.exe", StringComparison.OrdinalIgnoreCase) == true).Key) > 0, 5000));
            DateTime? asked = null;
            var identity = new ProgramIdentity(exe, null) { CheckCode = (_, start) => { asked = start; return null; } };
            identity.GuardedFrom(DateTimeOffset.FromFileTime(0));
            // Чужие модули (Windhawk и подобные) тест не касаются.
            Assert.Equal(passes, identity.Check(pid)?.Reason != DenialReason.InnerProcess);
            Assert.Equal(passes ? process.StartTime.ToUniversalTime() : null, asked);
        }
        finally
        {
            process.Kill(entireProcessTree: true);
        }
    }

    [Theory]
    [InlineData("rem", true)]
    [InlineData("rem --type=utility --inspect-port=0", false)]
    public void Inner_process_does_not_get_the_login(string comment, bool main)
    {
        var exe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        using var process = Process.Start(new ProcessStartInfo(exe, "/c ping -n 20 127.0.0.1 & " + comment) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        try
        {
            var identity = new ProgramIdentity(exe, null) { Inner = "type", Forbid = ["inspect-port"] };
            identity.GuardedFrom(DateTimeOffset.FromFileTime(0));
            // Windhawk вставляет неподписанные dll, а без прав службы не узнать, что их папка закрыта: отказ из-за модуля здесь возможен.
            Assert.Equal(main, identity.Check(process.Id)?.Reason != DenialReason.InnerProcess);
        }
        finally
        {
            process.Kill(entireProcessTree: true);
        }
    }
}
