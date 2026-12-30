using PawsOff.App;
using PawsOff.App.ViewModels;
using PawsOff.Core;

namespace PawsOff.Tests;

[Collection("Loc")]
public class ToastTests
{
    private const string Chrome = @"C:\Program Files\Chrome\chrome.exe", Steam = @"C:\Steam\steam.exe";
    private bool _busy;
    private readonly ToastQueue _queue;
    private readonly List<ToastChange> _changes = [];

    public ToastTests()
    {
        _queue = new ToastQueue(() => _busy);
        _queue.Changed += _changes.Add;
    }

    private static DenialEvent Denial(string path, int attempts = 1, string? publisher = "Someone", Guid? id = null, bool frozen = false) => new()
    {
        Id = id ?? Guid.NewGuid(), Time = Samples.Start, LastTime = Samples.Start, Process = new ProcessInfo(1, Samples.Start, path, publisher),
        ProgramIds = ["telegram"], Files = [], Attempts = attempts, Ancestry = [], FirstSeen = Samples.Start, Connections = [], Frozen = frozen,
    };

    private static ProtectedProgramState State(string id, ProtectionStatus status, string? problem = null) =>
        new(id, id.ToUpperInvariant(), ProgramKind.Other, status, @"C:\" + id, null, problem);

    private static SelfEvent Killed(Culprit? by = null) => new()
    {
        Id = Guid.NewGuid(), Time = Samples.Start, LastTime = Samples.Start, Kind = SelfEventKind.Killed, By = by,
    };

    private void Deny(string path) => _queue.Denied(Denial(path), "Telegram", true);

    private void Wait(double seconds, bool held = false)
    {
        for (var i = 0; i < seconds * 10; i++)
            _queue.Tick(TimeSpan.FromMilliseconds(100), held);
    }

    [Fact]
    public void Repeats_add_to_the_counter_but_not_to_the_time()
    {
        var id = Guid.NewGuid();
        _queue.Denied(Denial(Chrome, 1, id: id), "Telegram", true);
        Wait(9);
        _queue.Denied(Denial(Chrome, 4, id: id), "Telegram", true);
        // Второй процесс той же программы это та же строка.
        _queue.Denied(Denial(Chrome, 2), "Telegram", true);

        Assert.Equal(6, Assert.Single(Assert.IsType<DeniedToast>(_queue.Current).Items).Count);
        Wait(1.2);
        Assert.Null(_queue.Current);
        // Уведомление ушло, та же запись его не возвращает.
        _queue.Denied(Denial(Chrome, 9, id: id), "Telegram", true);
        Wait(1);
        Assert.Null(_queue.Current);
        Assert.False(_queue.NeedsTick);
    }

    [Fact]
    public void Browser_that_loses_logins_is_told_about_once()
    {
        var losing = State("chrome", ProtectionStatus.Protected) with { LosesLogins = true };
        _queue.Loses(losing with { LosesLogins = false });
        Assert.Null(_queue.Current);
        _queue.Loses(losing);
        Assert.Equal("CHROME", Assert.IsType<LosesToast>(_queue.Current).Name);
        _queue.Dismiss();
        _queue.Loses(losing);
        Assert.Null(_queue.Current);
    }

    [Fact]
    public void Decoy_that_left_is_told_about_and_goes_away_by_itself()
    {
        _queue.DecoyLeft("Exodus");
        Assert.Equal("Exodus", Assert.IsType<DecoyToast>(_queue.Current).Name);
        Wait(21);
        Assert.Null(_queue.Current);

        // Просьба перезапустить программы висит сколько угодно, а об установке надо сказать сейчас.
        _queue.Stale(Stale("discord"));
        _queue.DecoyLeft("Signal");
        Assert.IsType<DecoyToast>(_queue.Current);
        _queue.Stale(Stale("firefox"));
        Assert.IsType<DecoyToast>(_queue.Current);
        Wait(22);
        Assert.Equal(["DISCORD", "FIREFOX"], Assert.IsType<StaleToast>(_queue.Current).Names);
    }

    // Открыт один Phoenix, а папок у него две: своя и старого Discord.
    [Fact]
    public void Program_that_holds_two_folders_is_asked_to_restart_once()
    {
        _queue.Stale(Stale("discord") with { OpenAs = "PHOENIX" });
        _queue.Stale(Stale("phoenix"));

        var toast = Assert.IsType<StaleToast>(_queue.Current);
        Assert.Equal(["PHOENIX"], toast.Names);
        Assert.Equal(["discord", "phoenix"], toast.Ids);
    }

    private static ProtectedProgramState Stale(string id, bool stale = true) => State(id, ProtectionStatus.Protected) with { Stale = stale };

    [Fact]
    public void Programs_left_from_the_last_guard_share_one_toast_until_restarted()
    {
        _queue.Self(Killed(), true);
        _queue.Stale(Stale("firefox"));
        _queue.Stale(Stale("vivaldi"));
        Assert.IsType<SelfToast>(_queue.Current);
        Wait(16);
        Assert.Equal(["FIREFOX", "VIVALDI"], Assert.IsType<StaleToast>(_queue.Current).Names);
        // Само не уходит, и отказ его не вытесняет.
        Wait(30);
        Deny(Steam);
        Assert.IsType<StaleToast>(_queue.Current);
        _queue.Stale(Stale("firefox", false));
        Assert.Equal(["VIVALDI"], Assert.IsType<StaleToast>(_queue.Current).Names);
        _queue.Stale(Stale("vivaldi", false));
        Assert.IsNotType<StaleToast>(_queue.Current);
    }

    [Fact]
    public void Dismissed_stale_toast_stays_away_and_an_unread_one_returns_after_a_game()
    {
        _queue.Stale(Stale("firefox"));
        _busy = true;
        Wait(1);
        Assert.Null(_queue.Current);
        _busy = false;
        Wait(1);
        Assert.IsType<StaleToast>(_queue.Current);
        _queue.Dismiss();
        _queue.Stale(Stale("firefox"));
        Wait(2);
        Assert.Null(_queue.Current);
        Assert.False(_queue.NeedsTick);

        _queue.Stale(Stale("vivaldi"));
        _queue.Keep(["firefox"]);
        Assert.Null(_queue.Current);
    }

    [Fact]
    public void Another_program_adds_a_row_and_time_up_to_a_limit()
    {
        var shown = 0.0;
        for (var i = 0; _queue.Current is not null || i == 0; i++, shown += 4)
        {
            Deny($@"C:\{i}.exe");
            Wait(4);
        }

        Assert.InRange(shown, 24, 28);
    }

    [Fact]
    public void Mouse_stops_the_time()
    {
        Deny(Chrome);
        Wait(60, held: true);
        Assert.Equal(1, _queue.Left);
        Wait(10.1);
        Assert.Null(_queue.Current);
    }

    [Fact]
    public void Old_frozen_and_switched_off_denials_are_not_shown()
    {
        _queue.Denied(Denial(Chrome), "Telegram", false);
        _queue.Denied(Denial(Chrome, frozen: true), "Telegram", true);
        _queue.TellDenied = false;
        Deny(Chrome);

        Assert.Empty(_changes);
    }

    // Эти настройки лежат в файле, который может поправить и вор.
    [Theory]
    [InlineData(@"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", "Microsoft Windows")]
    [InlineData(@"C:\Users\a\Downloads\x.exe", null)]
    public void Settings_file_cannot_silence_scripts_and_unsigned_programs(string path, string? publisher)
    {
        _queue.TellDenied = false;
        _queue.Muted = [new(path, publisher)];
        _queue.Denied(Denial(path, publisher: publisher), "Telegram", true);
        Assert.IsType<DeniedToast>(_queue.Current);
    }

    [Fact]
    public void Muting_goes_by_path_and_signature_and_can_be_undone()
    {
        IReadOnlyList<MutedProgram> saved = [];
        _queue.MutedChanged += muted => saved = muted;
        Deny(Chrome);
        _queue.Mute();
        Assert.IsType<MutedToast>(_queue.Current);
        Assert.Equal(new MutedProgram(Chrome, "Someone"), Assert.Single(saved));
        _queue.Hide();

        _queue.Denied(Denial(Chrome.ToUpperInvariant()), "Telegram", true);
        Assert.Null(_queue.Current);
        _queue.Denied(Denial(Chrome, publisher: "Other"), "Telegram", true);
        Assert.NotNull(_queue.Current);
        _queue.Hide();
        _queue.Denied(Denial(@"C:\Temp\chrome.exe"), "Telegram", true);
        Assert.NotNull(_queue.Current);
        _queue.Mute();
        _queue.Unmute();
        Assert.Single(saved);
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\WindowsPowerShell\v1.0\PowerShell.exe", "Microsoft")]
    [InlineData(@"C:\Python\python.exe", "PSF")]
    [InlineData(Chrome, null)]
    public void Interpreters_and_unsigned_programs_cannot_be_muted(string path, string? publisher)
    {
        _queue.Denied(Denial(path, publisher: publisher), "Telegram", true);
        _queue.Mute();

        var shown = Assert.IsType<DeniedToast>(_queue.Current);
        Assert.Empty(_queue.Muted);
        Assert.Equal([ToastAction.Journal], ToastView.For(shown).Buttons.Select(b => b.Action));
    }

    [Fact]
    public void Busy_screen_gathers_denials_into_one_toast()
    {
        Deny(Chrome);
        _busy = true;
        Wait(1);
        Assert.Null(_queue.Current);
        Deny(Steam);
        Deny(Steam);
        Wait(60);
        Assert.Null(_queue.Current);
        _busy = false;
        Wait(1);

        var toast = Assert.IsType<DeniedToast>(_queue.Current);
        Assert.True(toast.Away);
        Assert.Equal([1, 2], toast.Items.Select(i => i.Count));
    }

    [Fact]
    public void Kill_is_shown_over_a_game_and_repeated_after_it()
    {
        _busy = true;
        _queue.Self(Killed(), true);
        Assert.False(Assert.IsType<SelfToast>(_queue.Current).Again);
        Wait(14);
        Assert.NotNull(_queue.Current);
        Wait(2);
        Assert.Null(_queue.Current);
        Wait(60);
        Assert.Null(_queue.Current);
        Assert.True(_queue.NeedsTick);
        _busy = false;
        Wait(1);
        Assert.True(Assert.IsType<SelfToast>(_queue.Current).Again);
        Wait(17);
        Assert.Null(_queue.Current);
        Assert.False(_queue.NeedsTick);
    }

    [Fact]
    public void Failure_is_shown_over_a_game_and_repeated_after_it()
    {
        _busy = true;
        _queue.Program(State("a", ProtectionStatus.Error));
        Wait(16);
        Assert.IsType<FailedToast>(_queue.Current);
        Wait(16);
        Assert.Null(_queue.Current);
        Wait(60);
        Assert.Null(_queue.Current);
        _busy = false;
        Wait(1);
        Assert.IsType<FailedToast>(_queue.Current);
        Wait(60);
        Assert.IsType<FailedToast>(_queue.Current);
    }

    [Fact]
    public void Closed_by_hand_over_a_game_is_not_repeated()
    {
        _busy = true;
        _queue.Self(Killed(), true);
        Wait(1);
        _queue.Dismiss();
        _busy = false;
        Wait(5);
        Assert.Null(_queue.Current);
    }

    [Fact]
    public void Game_closed_while_a_kill_is_on_screen_gives_it_full_time()
    {
        _busy = true;
        _queue.Self(Killed(), true);
        Wait(12);
        _busy = false;
        Wait(14);
        Assert.NotNull(_queue.Current);
        Wait(2);
        Assert.Null(_queue.Current);
    }

    [Fact]
    public void Kill_over_a_game_leaves_denials_waiting()
    {
        _busy = true;
        Deny(Chrome);
        _queue.Self(Killed(), true);
        Wait(20);
        Assert.Null(_queue.Current);
        _busy = false;
        Wait(1);
        Assert.IsType<SelfToast>(_queue.Current);
        Wait(16);
        Assert.True(Assert.IsType<DeniedToast>(_queue.Current).Away);
    }

    [Fact]
    public void Failure_waits_for_repair_and_stays_until_fixed()
    {
        _queue.Program(State("telegram", ProtectionStatus.Error, GuardProblem.NoData));
        Wait(14);
        Assert.Null(_queue.Current);
        Assert.False(_queue.IsDown);
        Wait(2);
        var toast = Assert.IsType<FailedToast>(_queue.Current);
        Assert.Equal(GuardProblem.NoData, toast.Problem);
        Assert.True(_queue.IsDown);
        Wait(300);
        Assert.Same(toast, _queue.Current);
        // Отказы сейчас только в журнал.
        Deny(Chrome);
        Assert.Same(toast, _queue.Current);

        _queue.Program(State("telegram", ProtectionStatus.Protected));
        Assert.Equal(new GuardOnToast("TELEGRAM"), _queue.Current);
        Assert.False(_queue.IsDown);
        Wait(7);
        Assert.Null(_queue.Current);
    }

    [Fact]
    public void Short_failure_is_silent()
    {
        _queue.Program(State("telegram", ProtectionStatus.Error));
        Wait(10);
        _queue.Program(State("telegram", ProtectionStatus.Protected));
        Wait(30);

        Assert.Empty(_changes);
    }

    [Fact]
    public void Closed_failure_reminds_once_then_repair_is_silent()
    {
        _queue.Program(State("telegram", ProtectionStatus.Error));
        Wait(16);
        _queue.Dismiss();
        Wait(1);
        Assert.IsType<StillFailedToast>(_queue.Current);
        Wait(10);
        Assert.Null(_queue.Current);
        Wait(60);
        Assert.Null(_queue.Current);
        Assert.True(_queue.IsDown);
        _queue.Program(State("telegram", ProtectionStatus.Protected));
        Wait(1);
        Assert.Null(_queue.Current);
        // Сломалось снова, это уже новая ошибка.
        _queue.Program(State("telegram", ProtectionStatus.Error));
        Wait(16);
        Assert.IsType<FailedToast>(_queue.Current);
    }

    [Fact]
    public void Two_failures_are_one_toast_until_both_are_fixed()
    {
        _queue.Reset([State("a", ProtectionStatus.Error), State("b", ProtectionStatus.Error)]);
        Wait(16);
        Assert.Equal(["a", "b"], Assert.IsType<FailedToast>(_queue.Current).Ids);
        _queue.Program(State("a", ProtectionStatus.Protected));
        Assert.Equal(["b"], Assert.IsType<FailedToast>(_queue.Current).Ids);
        _queue.Program(State("b", ProtectionStatus.Protected));
        Assert.IsType<GuardOnToast>(_queue.Current);
    }

    [Fact]
    public void Program_no_longer_guarded_takes_its_failure_away()
    {
        _queue.Program(State("a", ProtectionStatus.Error));
        Wait(16);
        _queue.Keep([]);

        Assert.Null(_queue.Current);
        Assert.False(_queue.IsDown);
        Assert.False(_queue.NeedsTick);
    }

    [Fact]
    public void Killed_service_goes_first_and_denials_follow()
    {
        Deny(Chrome);
        _queue.Self(Killed(), true);
        Assert.IsType<SelfToast>(_queue.Current);
        Deny(Steam);
        Assert.IsType<SelfToast>(_queue.Current);
        Wait(16);

        var denied = Assert.IsType<DeniedToast>(_queue.Current);
        Assert.Equal([Chrome, Steam], denied.Items.Select(i => i.Program.Path));
        Assert.False(denied.Away);
    }

    [Fact]
    public void Killed_service_does_not_claim_protection_while_something_is_broken()
    {
        Loc.Use("ru");
        string Note() => ToastView.For(_queue.Current!).Note;
        _queue.Self(Killed(), true);
        Assert.Contains("охрана снова включена", Note());
        _queue.Program(State("a", ProtectionStatus.Error));
        Assert.DoesNotContain("снова включена", Note());
        _queue.Program(State("a", ProtectionStatus.Protected));
        Assert.Contains("охрана снова включена", Note());
        _queue.Program(State("a", ProtectionStatus.Error));
        _queue.Keep([]);
        Assert.Contains("охрана снова включена", Note());
    }

    [Fact]
    public void Every_new_kill_is_told_but_the_same_one_only_once()
    {
        var kill = Killed();
        _queue.Self(kill, true);
        Wait(16);
        // Служба прислала журнал ещё раз.
        _queue.Self(kill, true);
        Wait(1);
        Assert.Null(_queue.Current);
        _queue.Self(kill with { Count = 2 }, true);
        Assert.IsType<SelfToast>(_queue.Current);
        _queue.Self(kill with { Count = 3 }, true);
        Wait(17);
        Assert.Null(_queue.Current);
        _queue.Self(Killed(), false);
        _queue.Self(Killed() with { Kind = SelfEventKind.WrongPin }, true);
        Assert.Null(_queue.Current);
    }

    private static SelfEvent Attack(SelfEventKind kind) => Killed() with { Kind = kind };

    private void Raise(string kind)
    {
        switch (kind)
        {
            case nameof(FailedToast):
                _queue.Program(State("x", ProtectionStatus.Error));
                break;
            case nameof(SelfToast):
                _queue.Self(Killed(), true);
                break;
            case nameof(DecoyToast):
                _queue.DecoyLeft("Exodus");
                break;
            case nameof(PluginToast):
                _queue.Plugins(Obs("a.dll"));
                break;
            case nameof(PlainStartToast):
                _queue.PlainStart("phoenix");
                break;
            case nameof(StaleToast):
                _queue.Stale(Stale("discord"));
                break;
            case nameof(LosesToast):
                _queue.Loses(State("chrome", ProtectionStatus.Protected) with { LosesLogins = true });
                break;
            case nameof(DeniedToast):
                Deny(Chrome);
                break;
            case nameof(GuardOnToast):
                _queue.Self(Attack(SelfEventKind.Resumed), true);
                break;
        }
    }

    private static readonly string[] Kinds =
    [
        nameof(FailedToast), nameof(SelfToast), nameof(DecoyToast), nameof(PluginToast), nameof(PlainStartToast),
        nameof(StaleToast), nameof(LosesToast), nameof(DeniedToast), nameof(GuardOnToast),
    ];

    public static TheoryData<string, string> Pairs()
    {
        var pairs = new TheoryData<string, string>();
        foreach (var first in Kinds)
            foreach (var second in Kinds.Where(k => k != first))
                pairs.Add(first, second);
        return pairs;
    }

    [Theory]
    [MemberData(nameof(Pairs))]
    public void More_important_goes_first_and_the_other_one_is_not_lost(string first, string second)
    {
        void Come(string kind)
        {
            Raise(kind);
            // Сбой показываем не сразу: вдруг починится.
            if (kind == nameof(FailedToast))
                for (var i = 0; i < 160 && _queue.Current is not FailedToast; i++)
                    _queue.Tick(TimeSpan.FromMilliseconds(100), held: false);
        }

        Come(first);
        var level = ToastQueue.Level(_queue.Current!);
        Assert.Equal(first, _queue.Current!.GetType().Name);
        var seen = new List<string>();
        _queue.Changed += _ => seen.Add(_queue.Current?.GetType().Name ?? "");
        Come(second);
        // Пока сбой дозревал, уведомление с таймером своё отвисело.
        var expected = second != nameof(FailedToast) && (seen.Count == 0 || ToastQueue.Level(_queue.Current!) >= level) ? first : second;
        Assert.Equal(expected, _queue.Current!.GetType().Name);
        seen.Add(first);
        for (var i = 0; i < 100; i++)
        {
            Wait(1);
            seen.Add(_queue.Current?.GetType().Name ?? "");
            if (_queue.Current is FailedToast { Attacks.Count: > 0 })
                seen.Add(nameof(SelfToast));
        }

        Assert.Contains(first, seen);
        // При сбое об отказах скажет только журнал.
        if ((first, second) is not (nameof(FailedToast), nameof(DeniedToast) or nameof(GuardOnToast)))
            Assert.Contains(second, seen);
        // То, что ждёт ответа, в конце снова на экране.
        if (new[] { first, second }.Where(k => k is not (nameof(SelfToast) or nameof(DecoyToast) or nameof(DeniedToast) or nameof(GuardOnToast))).ToArray() is { Length: > 0 } stays)
            Assert.Contains(_queue.Current!.GetType().Name, stays);
    }

    [Fact]
    public void Waiting_ones_get_one_turn_each_and_then_it_is_quiet()
    {
        _queue.Loses(State("chrome", ProtectionStatus.Protected) with { LosesLogins = true });
        _queue.Stale(Stale("discord"));
        _queue.PlainStart("phoenix");
        _queue.Plugins(Obs("a.dll"));
        _queue.Program(State("x", ProtectionStatus.Error));
        Wait(120);
        Assert.IsType<FailedToast>(_queue.Current);
        var changes = _changes.Count;
        Assert.InRange(changes, 5, 14);
        Assert.Contains(ToastChange.Returned, _changes);
        Wait(600);
        Assert.Equal(changes, _changes.Count);
    }

    [Fact]
    public void Flood_of_forged_requests_is_one_toast_and_hides_nothing()
    {
        _queue.Program(State("x", ProtectionStatus.Error));
        for (var i = 0; i < 400; i++)
        {
            _queue.Self(Attack(SelfEventKind.Forged), true);
            Wait(0.1);
        }

        var failed = Assert.IsType<FailedToast>(_queue.Current);
        Assert.Equal(400, Assert.Single(failed.Attacks).Count);
        _queue.Program(State("x", ProtectionStatus.Protected));
        Assert.IsType<SelfToast>(_queue.Current);
        Wait(16);
        Assert.IsType<GuardOnToast>(_queue.Current);
        Wait(7);
        _queue.Self(Attack(SelfEventKind.Forged), true);
        Assert.IsType<SelfToast>(_queue.Current);
        Wait(16);
        _queue.Self(Attack(SelfEventKind.Forged), true);
        Assert.Null(_queue.Current);
    }

    [Fact]
    public void Different_attacks_share_one_card()
    {
        Loc.Use("ru");
        _queue.Self(Killed(new(@"C:\a\taskkill.exe", null, null)), true);
        Wait(10);
        _queue.Self(Attack(SelfEventKind.Forged), true);
        Wait(10);
        var view = ToastView.For(Assert.IsType<SelfToast>(_queue.Current));
        Assert.Equal("2 попытки меня отключить", view.Title);
        Assert.Equal(["Охрану пытались снять без PIN", "Службу завершил taskkill.exe"], view.Rows.Select(r => r.ToString()));
        Wait(6);
        Assert.Null(_queue.Current);
    }

    [Fact]
    public void Card_does_not_change_under_the_mouse()
    {
        Deny(Chrome);
        Wait(1, held: true);
        _queue.DecoyLeft("Exodus");
        Wait(20, held: true);
        Assert.IsType<DeniedToast>(_queue.Current);
        // Важное под мышью ждёт недолго: курсор туда может поставить и вор.
        Wait(0.1);
        Assert.IsType<DecoyToast>(_queue.Current);
        Wait(0.1, held: true);
        _queue.Self(Killed(), true);
        Assert.IsType<DecoyToast>(_queue.Current);
        Wait(4, held: true);
        Assert.IsType<SelfToast>(_queue.Current);
    }

    [Fact]
    public void Decoy_that_waited_too_long_is_not_told_about()
    {
        _busy = true;
        _queue.DecoyLeft("Exodus");
        Wait(121);
        _busy = false;
        Wait(1);
        Assert.Null(_queue.Current);
    }

    [Fact]
    public void Attack_is_added_to_the_failure_on_screen()
    {
        _queue.Program(State("a", ProtectionStatus.Error));
        Wait(16);
        _queue.Self(Killed(), true);
        var failed = Assert.IsType<FailedToast>(_queue.Current);
        Assert.Single(failed.Attacks);
        Assert.Contains(ToastAction.SelfJournal, ToastView.For(failed).Buttons.Select(b => b.Action));
        Wait(16);
        Assert.IsType<FailedToast>(_queue.Current);
        // Второй сбой не ждёт, пока закроют первый.
        _queue.Program(State("b", ProtectionStatus.Error));
        Wait(16);
        Assert.Equal(["a", "b"], Assert.IsType<FailedToast>(_queue.Current).Ids);
    }

    [Theory]
    [InlineData(1, "1 раз")]
    [InlineData(3, "3 раза")]
    [InlineData(11, "11 раз")]
    [InlineData(22, "22 раза")]
    [InlineData(112, "112 раз")]
    public void Russian_numbers_agree(int number, string expected)
    {
        Loc.Use("ru");
        Assert.Equal(expected, Loc.N("Toast_Times", number));
    }

    [Fact]
    public void Row_keeps_the_end_of_the_name()
    {
        var row = ToastRow.For("C:\\Temp\\report\u202Efdp.exe");
        Assert.EndsWith(".exe", row.Tail);
        Assert.Equal(8, row.Tail.Length);
        Assert.DoesNotContain('\u202E', row.Head + row.Tail);
        Assert.Equal(("", "a.exe"), (ToastRow.For(@"C:\a.exe").Head, ToastRow.For(@"C:\a.exe").Tail));
    }

    private static ProtectedProgramState Obs(params string[] plugins) => State("obs", ProtectionStatus.Protected) with { NewPlugins = [.. plugins.Select(p => new KnownModule(p, p))] };

    [Fact]
    public void Plugin_question_replaces_the_plain_denial_and_leaves_when_answered()
    {
        _queue.Plugins(Obs("a.dll"));
        _queue.Denied(Denial(@"C:\obs64.exe") with { Reason = DenialReason.ForeignModule, Detail = "a.dll" }, "OBS", true);
        Assert.IsType<PluginToast>(_queue.Current);
        for (var i = 0; i < 100; i++)
            _queue.Tick(TimeSpan.FromSeconds(1), held: false);
        Assert.IsType<PluginToast>(_queue.Current);
        _queue.Plugins(Obs());
        Assert.Null(_queue.Current);
    }

    [Fact]
    public void Changed_code_has_its_own_words_and_the_same_question()
    {
        const string code = @"C:\u\app-1.2.0\resources\app.asar";
        _queue.Plugins(Obs(code));
        _queue.Denied(Denial(@"C:\u\app-1.2.0\Wallet.exe") with { Reason = DenialReason.AlteredCode, Detail = code }, "OBS", true);
        Assert.IsType<PluginToast>(_queue.Current);
        var text = ToastView.For(_queue.Current!);
        Assert.Contains(text.Buttons, b => b.Action == ToastAction.Trust);
    }

    [Fact]
    public void Foreign_module_from_elsewhere_is_still_an_ordinary_denial()
    {
        _queue.Denied(Denial(@"C:\obs64.exe") with { Reason = DenialReason.ForeignModule, Detail = @"C:\Temp\evil.dll" }, "OBS", true);
        Assert.IsType<DeniedToast>(_queue.Current);
    }

    [Fact]
    public void Plugin_question_waits_for_the_game_and_returns_after_it()
    {
        _busy = true;
        _queue.Plugins(Obs("a.dll"));
        Assert.Null(_queue.Current);
        _busy = false;
        _queue.Tick(TimeSpan.FromSeconds(1), held: false);
        Assert.IsType<PluginToast>(_queue.Current);
        _busy = true;
        _queue.Tick(TimeSpan.FromSeconds(1), held: false);
        Assert.Null(_queue.Current);
        _busy = false;
        _queue.Tick(TimeSpan.FromSeconds(1), held: false);
        Assert.IsType<PluginToast>(_queue.Current);
    }
}

public class SwipeTests
{
    private static Swipe Drag(params (double X, double Y, int At)[] points)
    {
        var swipe = new Swipe(0, 0, TimeSpan.Zero);
        foreach (var (x, y, at) in points)
            swipe.Move(x, y, TimeSpan.FromMilliseconds(at));
        return swipe;
    }

    [Fact]
    public void Far_or_fast_goes_away()
    {
        Assert.True(Drag((60, 0, 300), (120, 0, 900)).Release(120, TimeSpan.FromMilliseconds(2000)));
        Assert.True(Drag((20, 0, 20), (50, 0, 50)).Release(50, TimeSpan.FromMilliseconds(55)));
    }

    [Fact]
    public void Slow_short_left_and_vertical_stay()
    {
        Assert.False(Drag((40, 0, 400), (80, 0, 900)).Release(80, TimeSpan.FromMilliseconds(1500)));
        Assert.False(Drag((10, 0, 5)).Release(10, TimeSpan.FromMilliseconds(8)));
        Assert.False(Drag((-200, 0, 50)).Release(-200, TimeSpan.FromMilliseconds(60)));
        Assert.Equal(-30, Drag((-200, 0, 50)).Offset);
        Assert.False(Drag((8, 60, 50)).IsActive);
    }
}
