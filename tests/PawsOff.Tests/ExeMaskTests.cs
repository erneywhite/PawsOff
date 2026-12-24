using PawsOff.Core;
using PawsOff.Core.Catalog;
using PawsOff.Protection;

namespace PawsOff.Tests;

public sealed class ExeMaskTests
{
    private const string Root = @"C:\Users\demo\AppData\Local\Discord\";
    private static readonly string[] Templates = [@"%LOCALAPPDATA%\Discord\app-*\Discord.exe", @"%LOCALAPPDATA%\Discord\phoenix-*\Discord.exe"];

    [Fact]
    public void One_found_version_gives_masks_for_all_of_them()
    {
        var masks = ExeMask.For(Root + @"app-1.0.9275\Discord.exe", Templates);
        Assert.Equal([Root + @"app-*\Discord.exe", Root + @"phoenix-*\Discord.exe"], masks);
        Assert.Contains(masks, m => ExeMask.Matches(m, Root + @"phoenix-2.0.102170\Discord.exe"));
    }

    [Theory]
    [InlineData(@"C:\Users\demo\AppData\Local\Discord\app-1\x\Discord.exe")]
    [InlineData(@"C:\Users\demo\AppData\Local\Discord\evil\Discord.exe")]
    [InlineData(@"C:\Users\demo\AppData\Local\Discord\app-1\Update.exe")]
    [InlineData(@"C:\Users\other\AppData\Local\Discord\app-1\Discord.exe")]
    public void Other_places_do_not_match(string path) => Assert.False(ExeMask.Matches(Root + @"app-*\Discord.exe", path));

    [Fact]
    public void Program_outside_the_catalog_place_gets_no_masks()
    {
        Assert.Empty(ExeMask.For(@"D:\Portable\Discord.exe", Templates));
        Assert.Empty(ExeMask.For(@"C:\x\Telegram.exe", [@"%APPDATA%\Telegram Desktop\Telegram.exe"]));
        Assert.Empty(ExeMask.For(@"C:\x\a.exe", [@"%APPDATA%\x\*.exe"]));
    }

    [Fact]
    public void Helper_is_let_in_only_at_its_own_place()
    {
        var helpers = ExeMask.Helpers(@"C:\Program Files\obs-studio\bin\64bit\obs64.exe", ProgramCatalog.Load().Single(e => e.Id == "obs").Helpers);
        bool Known(string path) => helpers.Any(h => ExeMask.Matches(h, path));
        Assert.True(Known(@"C:\Program Files\obs-studio\obs-plugins\64bit\obs-browser-page.exe"));
        Assert.False(Known(@"C:\Temp\obs-plugins\64bit\obs-browser-page.exe"));
        Assert.False(Known(@"C:\Program Files\obs-studio\bin\64bit\obs-ffmpeg-mux.exe"));
    }

    [Fact]
    public void Mask_alone_never_lets_a_program_in()
    {
        var self = Environment.ProcessPath!;
        var mask = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(self)!)!, "*", Path.GetFileName(self));
        // Папка подошла, но издатель не тот.
        Assert.Equal(DenialReason.BadSignature, new ProgramIdentity(@"C:\nope.exe", "Nobody", masks: [mask]).Check(Environment.ProcessId)!.Reason);
        // Издателя нет совсем: маска не действует.
        Assert.Equal(DenialReason.OtherProgram, new ProgramIdentity(@"C:\nope.exe", null, masks: [mask]).Check(Environment.ProcessId)!.Reason);
    }
}
