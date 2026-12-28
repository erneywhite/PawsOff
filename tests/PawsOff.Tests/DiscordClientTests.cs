using PawsOff.App;
using PawsOff.App.Backend;
using PawsOff.App.ViewModels;
using PawsOff.Core;
using PawsOff.Core.Catalog;

namespace PawsOff.Tests;

[Collection("Loc")]
public sealed class DiscordClientTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("pawsoff-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    private string Install(string folder)
    {
        var exe = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, folder)).FullName, "Discord.exe");
        File.WriteAllText(exe, "");
        return exe;
    }

    private DiscordClient? Look(params string[] running) => DiscordClient.Look(_root, () => running);

    private void Choose(string distribution) => File.WriteAllText(Path.Combine(_root, "launcher_settings.toml"), $"distribution = \"{distribution}\"\r\n");

    [Fact]
    public void Client_is_told_by_what_is_installed_chosen_and_running()
    {
        Assert.Null(Look());
        Assert.Null(DiscordClient.Look(Path.Combine(_root, "нет"), () => []));

        var old = Install("app-1.0.9275");
        Install("app-1.0.998");
        // Папка без самой программы остаётся после неудачного обновления.
        Directory.CreateDirectory(Path.Combine(_root, "app-1.0.9999"));
        Assert.Equal(new(false, "1.0.9275", false, true, false), Look());
        Assert.Equal(new(false, "1.0.9275", true, true, false), Look(old));

        // Phoenix скачался, но Discord на него ещё не перешёл.
        var phoenix = Install("phoenix-2.0.102170");
        Assert.False(Look()!.IsPhoenix);
        Choose("phoenix");
        Assert.Equal(new(true, "2.0.102170", false, true, true), Look());
        Assert.Equal(new(true, "2.0.102170", true, true, true), Look(phoenix));
        // Старый запустили руками.
        Assert.Equal(new(false, "1.0.9275", true, true, true), Look(old));
        Assert.True(Look(old, phoenix)!.IsPhoenix);

        Directory.Delete(Path.Combine(_root, "app-1.0.9275"), true);
        Directory.Delete(Path.Combine(_root, "app-1.0.998"), true);
        Choose("app");
        Assert.Equal(new(true, "2.0.102170", false, false, true), Look());
    }

    [Fact]
    public void Old_folder_is_named_and_explained_only_when_phoenix_is_in_use()
    {
        Loc.Use("en");
        DiscordClient phoenix = new(true, "2.0.1", true, true, true), clean = phoenix with { HasOld = false }, old = new(false, "1.0.9", false, true, true);
        Assert.Equal("Discord (old client)", DiscordClient.NameOf("discord", "Discord", phoenix));
        Assert.Equal("Discord", DiscordClient.NameOf("discord", "Discord", old));
        Assert.Equal("Discord", DiscordClient.NameOf("discord", "Discord", null));
        Assert.Equal("Discord Phoenix", DiscordClient.NameOf("discord-phoenix", "Discord Phoenix", phoenix));

        string[] Say(DiscordClient client, string id) => [.. client.Facts(id).Select(f => f.Value)];
        Assert.Equal(["Phoenix 2.0.1, running", Loc.T("Client_WhyOld"), Loc.T("Client_LooseLeft")], Say(phoenix, "discord"));
        Assert.Equal(["Phoenix 2.0.1, running", Loc.T("Client_WhyOld")], Say(clean, "discord"));
        Assert.Equal(["old client 1.0.9, not running", Loc.T("Client_Loose")], Say(old, "discord"));
        Assert.Equal([Loc.T("Client_LooseUsual")], Say(old with { HasPhoenix = false }, "discord"));
        Assert.Equal(["Phoenix 2.0.1, running"], Say(phoenix, "discord-phoenix"));
    }

    [Theory]
    [InlineData("discord-ptb")]
    [InlineData("discord-canary")]
    public void Test_clients_say_nothing_about_the_usual_one(string id)
    {
        Loc.Use("en");
        var model = new ProgramsViewModel(discord: () => new(true, "2.0.1", true, true, true));
        ProgramCard card = new(id, id, ProgramKind.Discord, ProtectionLevel.Must, true, false, "Discord Inc.", @"C:\d\Discord.exe", [@"C:\d\" + id], null, ProgramChoice.Guard, null);
        model.Load(new([card], [], []), new Dictionary<string, ProtectedProgramState>());
        model.Select(id);
        var facts = model.Page!.Facts;
        Assert.Contains(facts, f => f.Value == Loc.T("Client_LooseScripts"));
        Assert.DoesNotContain(facts, f => f.Value.Contains("Phoenix"));
    }

    [Fact]
    public void Only_folders_of_the_old_client_are_removed()
    {
        foreach (var name in new[] { "app-1.0.9275", "app-1.0.998", "app-", "app-data", "phoenix-2.0.1", "phoenix", "packages" })
            Directory.CreateDirectory(Path.Combine(_root, name));
        Assert.Equal(["app-1.0.9275", "app-1.0.998"], DiscordClient.OldFolders(_root).Select(Path.GetFileName).Order());
        Assert.Empty(DiscordClient.OldFolders(Path.Combine(_root, "нет")));
    }

    [Fact]
    public void Old_data_is_offered_for_deletion_only_when_phoenix_has_its_own_login()
    {
        Loc.Use("en");
        var asked = new List<string>();
        DiscordClient? client = new(true, "2.0.1", false, true, true);
        ProgramCard Card(string id) => new(id, id, ProgramKind.Discord, ProtectionLevel.Must, true, false, "Discord Inc.", @"C:\d\Discord.exe", [@"C:\d\" + id], null, ProgramChoice.Guard, null);
        ProtectedProgramState State(string id) => new(id, id, ProgramKind.Discord, ProtectionStatus.Protected, @"C:\d\" + id, "Discord Inc.", null);
        string Offer(bool login, bool leftovers, ProtectionStatus phoenix = ProtectionStatus.Protected)
        {
            var model = new ProgramsViewModel(discord: () => client, askClear: asked.Add);
            model.Load(new([Card("discord"), Card("discord-phoenix")], [], []), new Dictionary<string, ProtectedProgramState>
            {
                ["discord"] = State("discord") with { Leftovers = leftovers },
                ["discord-phoenix"] = State("discord-phoenix") with { HasLogin = login, Status = phoenix },
            });
            model.Select("discord");
            model.AskClear();
            return model.Page!.ClearSay;
        }

        Assert.Equal(Loc.T("Clear_Say"), Offer(login: true, leftovers: true));
        Assert.Equal(["discord"], asked);
        Assert.Empty(Offer(login: false, leftovers: true));
        Assert.Empty(Offer(login: true, leftovers: true, ProtectionStatus.Off));

        client = client with { IsOpen = true };
        Assert.StartsWith(Loc.T("Clear_QuitFirst"), Offer(login: true, leftovers: true));
        client = client with { IsOpen = false, HasOld = false };
        Assert.Empty(Offer(login: true, leftovers: false));
        Assert.Equal(Loc.T("Clear_SayData"), Offer(login: true, leftovers: true));
        asked.RemoveAt(1);
        client = client with { IsPhoenix = false, HasOld = true };
        Assert.Empty(Offer(login: true, leftovers: true));
        Assert.Single(asked);
    }

    [Fact]
    public void Phoenix_in_the_old_folder_is_called_phoenix()
    {
        const string root = @"C:\Users\Bob\AppData\Local\Discord\";
        string? OpenAs(string id, params string[] paths) => ProgramCatalog.OpenAs(id, paths, ProfileEnvironment.For(@"C:\Users\Bob"), ProgramCatalog.Load());
        string phoenix = root + @"phoenix-2.0.102170\Discord.exe", old = root + @"app-1.0.9275\Discord.exe";

        Assert.Equal("Discord Phoenix", OpenAs("discord", phoenix, phoenix));
        Assert.Null(OpenAs("discord-phoenix", phoenix));
        Assert.Null(OpenAs("discord", old));
        Assert.Null(OpenAs("discord", old, phoenix));
        Assert.Null(OpenAs("discord"));
        Assert.Null(OpenAs("discord", @"D:\чужое\Discord.exe"));

        Loc.Use("en");
        Assert.Contains("Discord Phoenix", PawsOff.App.ViewModels.ProgramsViewModel.ProblemText(GuardProblem.Running, "Discord Phoenix"));
        Assert.Equal(Loc.T("Problem_Running"), PawsOff.App.ViewModels.ProgramsViewModel.ProblemText(GuardProblem.Running));
    }
}
