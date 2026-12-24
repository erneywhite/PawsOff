using PawsOff.App.Backend;
using PawsOff.App.ViewModels;
using PawsOff.Core;

namespace PawsOff.Tests;

public sealed class PhoenixTests
{
    private const string Exe = "\"C:\\Users\\demo\\AppData\\Local\\Discord\\Discord.exe\"";
    private readonly List<string?> _lines = ["", "--processStart Discord.exe"];
    private Dictionary<int, string?> _running = [];
    private int _asked, _forgot, _told;
    private bool _agree = true;

    private PhoenixKeeper Keeper() => new(
        new PhoenixStart(() => [.. _lines.Select((_, i) => new LaunchLine(LaunchKind.Shortcut, i.ToString(), () => _lines[i], line => _lines[i] = line))],
            () => _running, () => _forgot++),
        _ => { _asked++; return _agree; }, () => _told++) { Settle = TimeSpan.Zero };

    private static ProgramList List(ProtectionStatus? status, bool login = false) => new([], [],
        status is { } s ? [new(PhoenixStart.Id, "Discord Phoenix", ProgramKind.Discord, s, @"C:\x", null, null) { HasLogin = login }] : []);

    private static Task<GuardActionResult> Yes(string id) => Task.FromResult(GuardActionResult.Ok);

    [Theory]
    [InlineData("", "--secrets file")]
    [InlineData("--processStart Discord.exe", "--processStart Discord.exe --process-start-args \"--secrets file\"")]
    [InlineData(Exe + " --processStart Discord.exe --process-start-args \"--start-inactive --start-minimized\"",
        Exe + " --processStart Discord.exe --process-start-args \"--start-inactive --start-minimized --secrets file\"")]
    [InlineData(Exe + " --url -- \"%1\"", Exe + " --secrets file --url -- \"%1\"")]
    [InlineData(Exe, Exe + " --secrets file")]
    public void Key_goes_where_phoenix_reads_it_and_comes_off_cleanly(string before, string after)
    {
        Assert.Equal(after, PhoenixStart.Add(before));
        Assert.Equal(after, PhoenixStart.Add(after));
        Assert.Equal(before, PhoenixStart.Remove(after));
    }

    [Fact]
    public void Other_store_is_replaced() => Assert.Equal("--no-tray --secrets file", PhoenixStart.Add("--no-tray --secrets keychain"));

    [Fact]
    public async Task Nothing_changes_before_consent()
    {
        _agree = false;
        var guarded = false;
        var result = await Keeper().GuardAsync(PhoenixStart.Id, id => { guarded = true; return Yes(id); });
        Assert.Equal(GuardProblem.Declined, result.Error);
        Assert.False(guarded);
        Assert.Equal(["", "--processStart Discord.exe"], _lines);
    }

    [Fact]
    public async Task Other_programs_are_not_asked_about()
    {
        Assert.True((await Keeper().GuardAsync("discord", Yes)).Success);
        Assert.Equal(0, _asked);
    }

    [Fact]
    public async Task Failed_guard_takes_the_key_back()
    {
        await Keeper().GuardAsync(PhoenixStart.Id, _ => Task.FromResult(new GuardActionResult(false, GuardProblem.NotSaved)));
        Assert.Equal(["", "--processStart Discord.exe"], _lines);
    }

    [Fact]
    public async Task Erased_key_returns_and_refusal_removes_it()
    {
        var keeper = Keeper();
        await keeper.GuardAsync(PhoenixStart.Id, Yes);
        await keeper.Load(List(ProtectionStatus.Protected));
        _lines[0] = "";
        await keeper.CheckAsync();
        Assert.All(_lines, l => Assert.True(PhoenixStart.Has(l!)));
        await keeper.Load(List(null));
        Assert.Equal(["", "--processStart Discord.exe"], _lines);
    }

    [Fact]
    public async Task Without_guard_a_key_set_by_hand_stays()
    {
        _lines[0] = "--secrets file";
        await Keeper().Load(List(null));
        Assert.Equal("--secrets file", _lines[0]);
    }

    [Fact]
    public async Task Old_login_is_erased_only_when_the_new_one_is_locked_away()
    {
        var keeper = Keeper();
        await keeper.Load(List(ProtectionStatus.Off, login: true));
        await keeper.Load(List(ProtectionStatus.Protected));
        Assert.Equal(0, _forgot);
        _running = new() { [1] = Exe };
        await keeper.Load(List(ProtectionStatus.Protected, login: true));
        Assert.Equal(0, _forgot);
        _running = new() { [2] = Exe + " --secrets file" };
        await keeper.CheckAsync();
        Assert.Equal(1, _forgot);
    }

    [Fact]
    public async Task Guard_removed_while_the_window_was_closed_still_cleans_up()
    {
        _lines[0] = "--secrets file";
        var remembered = true;
        var keeper = new PhoenixKeeper(new PhoenixStart(() => [new(LaunchKind.Shortcut, "0", () => _lines[0], l => _lines[0] = l)], () => _running, () => { }),
            _ => true, () => { }, changed: true, remember: v => remembered = v);
        await keeper.Load(List(null));
        Assert.Equal("", _lines[0]);
        Assert.False(remembered);
    }

    [Fact]
    public async Task Start_without_the_key_is_told_once_per_process()
    {
        var keeper = Keeper();
        _running = new() { [1] = Exe + " --secrets file", [2] = null };
        await keeper.Load(List(ProtectionStatus.Protected));
        Assert.Equal(0, _told);
        _running = new() { [3] = Exe };
        await keeper.CheckAsync();
        await keeper.CheckAsync();
        Assert.Equal(1, _told);
        _running = new() { [4] = Exe };
        await keeper.CheckAsync();
        Assert.Equal(2, _told);
    }

    [Fact]
    public void Warning_waits_for_the_game_to_end()
    {
        var busy = true;
        var queue = new ToastQueue(() => busy);
        queue.PlainStart(PhoenixStart.Id);
        Assert.Null(queue.Current);
        busy = false;
        queue.Tick(TimeSpan.FromSeconds(1), held: false);
        Assert.IsType<PlainStartToast>(queue.Current);
        busy = true;
        queue.Tick(TimeSpan.FromSeconds(1), held: false);
        Assert.Null(queue.Current);
        busy = false;
        queue.Tick(TimeSpan.FromSeconds(1), held: false);
        Assert.IsType<PlainStartToast>(queue.Current);
    }
}
