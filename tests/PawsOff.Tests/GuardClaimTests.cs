using PawsOff.Core;
using PawsOff.Core.Catalog;
using PawsOff.Protection;

namespace PawsOff.Tests;

/// <summary>Служба просит стража взять папку под охрану. Взломанная служба не должна выбрать ни папку, ни кого в неё пускать.</summary>
public sealed class GuardClaimTests
{
    private const string Me = @"C:\Users\demo", Usual = Me + @"\AppData\Roaming\Telegram Desktop\tdata", Exe = Me + @"\AppData\Roaming\Telegram Desktop\Telegram.exe";
    private static readonly IReadOnlyList<CatalogEntry> Catalog = ProgramCatalog.Load();
    private static readonly string[] Closed = [@"C:\ProgramData\PawsOff", @"C:\Windows", Me + @"\AppData\Roaming\discord\Local Storage"];

    private static VaultConfig? Check(string id, string place, string exe, string? profile = Me) =>
        GuardClaim.Check(new(id, place, exe, "S-1-5-21-1"), Catalog, profile, Closed);

    [Fact]
    public void Everything_but_the_place_comes_from_the_catalog()
    {
        var config = Check("telegram", Usual, Exe)!;
        Assert.Equal(("Telegram FZ-LLC", "Telegram Desktop", VaultStage.Taking), (config.Publisher, config.Name, config.Stage));

        const string far = @"D:\Portable\Telegram\tdata";
        Assert.NotNull(Check(ProgramId.OfCopy("telegram", far), far, @"D:\Portable\Telegram\Telegram.exe"));

        var steam = Check("steam", Me + @"\AppData\Local\Steam", @"D:\Steam\steam.exe")!;
        Assert.Equal(("steamui", @"package\tmp\steamui"), (steam.Code!.Folder, steam.Code.Staging));
        Assert.Null(steam.CodeAt);

        var obs = Check("obs", Me + @"\AppData\Roaming\obs-studio", @"C:\Program Files\obs-studio\bin\64bit\obs64.exe")!;
        Assert.Equal(2, obs.Masks.Count);
        Assert.NotEmpty(obs.Plugins);
        var phoenix = Check("discord-phoenix", Me + @"\AppData\Roaming\discord\phoenix", Me + @"\AppData\Local\Discord\phoenix-1.0.3\Discord.exe")!;
        Assert.Equal("--secrets file", phoenix.Require);
        Assert.Contains(phoenix.Masks, m => m.Contains("phoenix-*"));
    }

    [Theory]
    [InlineData("evil", Usual, Exe)]
    [InlineData(@"..\..\x", Usual, Exe)]
    [InlineData("telegram-00000000", Usual, Exe)]
    [InlineData("chrome", Usual, Exe)]
    [InlineData("telegram", Usual, Me + @"\Downloads\thief.exe")]
    [InlineData("telegram", @"C:\Users\other\AppData\Roaming\Telegram Desktop\tdata", Exe)]
    [InlineData("telegram", Usual, @"C:\Users\other\Telegram.exe")]
    [InlineData("telegram", @"\\server\share\tdata", Exe)]
    [InlineData("telegram", Usual + @"\..\tdata", Exe)]
    [InlineData("telegram", "tdata", Exe)]
    [InlineData("telegram", @"D:\", Exe)]
    [InlineData("telegram", Me, Exe)]
    [InlineData("telegram", @"C:\Users", Exe)]
    [InlineData("telegram", @"C:\ProgramData", Exe)]
    [InlineData("telegram", @"C:\ProgramData\PawsOff\vaults\discord", Exe)]
    [InlineData("telegram", @"C:\Windows\System32\config", Exe)]
    [InlineData("telegram", Me + @"\AppData\Roaming\discord", Exe)]
    [InlineData("telegram", Me + @"\AppData\Roaming\discord\Local Storage\leveldb", Exe)]
    [InlineData("obs", Me + @"\Documents", @"C:\Program Files\obs-studio\bin\64bit\obs64.exe")]
    public void Strange_request_is_refused(string id, string place, string exe) => Assert.Null(Check(id, place, exe));

    [Fact]
    public void Unknown_user_is_refused() => Assert.Null(Check("telegram", Usual, Exe, profile: null));

    [Fact]
    public void Folder_without_the_marks_is_not_program_data()
    {
        using var folder = new TempFolder();
        var telegram = Catalog.Single(e => e.Id == "telegram");
        Assert.False(GuardClaim.HasMarks(telegram, folder.Path));
        File.WriteAllText(folder.File("key_datas"), "");
        Assert.True(GuardClaim.HasMarks(telegram, folder.Path));
    }

    [Fact]
    public void Firefox_folder_is_taken_with_all_its_profiles()
    {
        using var folder = new TempFolder();
        var firefox = Catalog.Single(e => e.Id == "firefox");
        var profiles = folder.File("Profiles");
        Directory.CreateDirectory(profiles + @"\one.default");
        Assert.False(GuardClaim.HasMarks(firefox, profiles));
        File.WriteAllText(profiles + @"\one.default\cookies.sqlite", "");
        Assert.True(GuardClaim.HasMarks(firefox, profiles));
        Assert.True(GuardClaim.HasMarks(firefox, profiles + @"\one.default"));
        Assert.False(GuardClaim.HasMarks(firefox, folder.Path));
        Assert.Contains("marionette", Check("firefox", Me + @"\AppData\Roaming\Mozilla\Firefox\Profiles", @"C:\Program Files\Mozilla Firefox\firefox.exe")!.Forbid);
    }

    [Theory]
    [InlineData(@"C:\Program Files\Mozilla Firefox\pingsender.exe", "Mozilla Corporation", true)]
    [InlineData(@"C:\Program Files\Mozilla Firefox\pingsender.exe", null, false)]
    [InlineData(@"C:\Temp\pingsender.exe", "Mozilla Corporation", false)]
    [InlineData(@"C:\Program Files\Mozilla Firefox\updater.exe", "Mozilla Corporation", false)]
    public void Only_the_real_helper_is_refused_silently(string path, string? publisher, bool quiet) =>
        Assert.Equal(quiet, Check("firefox", Me + @"\AppData\Roaming\Mozilla\Firefox\Profiles", @"C:\Program Files\Mozilla Firefox\firefox.exe")!.IsQuiet(path, publisher));

    [Theory]
    [InlineData(@"C:\Program Files\Google\Chrome\Application\159.0.8154.113\Installer\setup.exe", "Google LLC", true)]
    [InlineData(@"C:\Program Files\Google\Chrome\Application\159.0.8154.113\Installer\setup.exe", null, false)]
    [InlineData(@"C:\Program Files\Google\Chrome\Application\setup.exe", "Google LLC", false)]
    [InlineData(@"C:\Temp\159\Installer\setup.exe", "Google LLC", false)]
    public void Installer_of_any_version_is_refused_silently(string path, string? publisher, bool quiet) =>
        Assert.Equal(quiet, Check("chrome", Me + @"\AppData\Local\Google\Chrome\User Data", @"C:\Program Files\Google\Chrome\Application\chrome.exe")!.IsQuiet(path, publisher));

    [Fact]
    public void Background_error_goes_to_the_log_and_not_to_the_process()
    {
        string? told = null;
        Background.Run(() => throw new IOException("диск"), m => told = m);
        Assert.Contains("диск", told);
    }
}
