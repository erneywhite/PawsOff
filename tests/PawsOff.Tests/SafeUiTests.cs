using Microsoft.Win32;
using PawsOff.App;
using PawsOff.App.Backend;
using PawsOff.App.ViewModels;
using PawsOff.Core;
using PawsOff.Core.Safe;

namespace PawsOff.Tests;

/// <summary>Страж понарошку: отвечает, что велено, и помнит, о чём просили.</summary>
internal sealed class SafeClient : ISafeClient
{
    public Task<SafeResult> RemoveEmptyAsync() => Task.FromResult(SafeResult.Unavailable);
    public SafeResult Answer { get; set; } = new(new PinResult(PinOutcome.Ok));
    public List<string> Calls { get; } = [];
    public bool HelloOn { get; set; }
    public event Action<SafeInfo?>? Changed { add { } remove { } }
    public event Action<SafeKnock>? Knocked { add { } remove { } }

    private Task<SafeResult> Do(string call)
    {
        Calls.Add(call);
        return Task.FromResult(Answer);
    }

    public Task<SafeResult> CreateAsync(string pin, string key, string place, string view, bool old) => Do($"create {place} {view} {old}");
    public Task<SafeResult> OpenAsync(string pin, int? minutes) => Do($"open {minutes}");
    public Task<SafeResult> ExtendAsync(int minutes) => Do($"extend {minutes}");
    public Task<SafeResult> CloseAsync() => Do("close");
    public Task<SafeResult> CheckAsync(bool on) => Do($"check {on}");
    public Task<SafeResult> AllowAsync(string pin, string exe) => Do("allow " + exe);
    public Task<SafeResult> ForbidAsync(string exe) => Do("forbid " + exe);
    public Task<SafeResult> ForgetAsync(string pin, string key) => Do("forget");
}

[Collection("Loc")]
public class SafeToastTests
{
    private static readonly DateTimeOffset Start = Samples.Start;
    private static readonly SafeInfo Closed = new(SafeStatus.Closed, @"C:\Users\demo\Сейф", @"D:\s"), Open = Closed with { Status = SafeStatus.Open, Until = Start.AddMinutes(15) };
    private static readonly SafeBusy Word = new(@"C:\Office\WINWORD.EXE", "report.docx");
    private readonly ToastQueue _queue;
    private bool _busy;
    private TimeSpan _clock = TimeSpan.FromHours(1);

    public SafeToastTests() => _queue = new(() => _busy, () => _clock);

    private void Wait(double seconds)
    {
        for (var i = 0; i < seconds * 10; i++)
        {
            _clock += TimeSpan.FromMilliseconds(100);
            _queue.Tick(TimeSpan.FromMilliseconds(100), held: false);
        }
    }

    [Fact]
    public void Pin_is_asked_once_for_each_visit_to_a_closed_safe()
    {
        var visits = new SafeVisits();
        Assert.False(visits.Look(0));
        Assert.True(visits.Look(1));
        // Человек ответил «Отмена», а Проводник перечитал папку.
        Assert.False(visits.Look(1));
        // Второе окно, потом вышел и вернулся.
        Assert.True(visits.Look(2));
        Assert.False(visits.Look(0));
        Assert.True(visits.Look(1));
        // Сейф закрылся при открытом окне: человек никуда не заходил.
        visits.Closed();
        Assert.False(visits.Look(1));
        Assert.False(visits.Look(0));
        Assert.True(visits.Look(1));
    }

    [Fact]
    public void Check_after_a_power_cut_is_told_once_and_names_wait_for_the_open_safe()
    {
        var told = new List<DateTimeOffset>();
        _queue.CheckTelling += told.Add;
        var broken = Closed with { CheckedAt = Start, Damaged = 1 };
        _queue.Safe(broken, Start);
        Assert.Equal(new SafeCheckedToast(1, []).Damaged, Assert.IsType<SafeCheckedToast>(_queue.Current).Damaged);
        _queue.Safe(broken with { Status = SafeStatus.Open, DamagedFiles = ["a.txt"] }, Start);
        Wait(1);
        Assert.Equal(["a.txt"], Assert.IsType<SafeCheckedToast>(_queue.Current).Files);
        // Файл заменили целым.
        _queue.Safe(Open with { CheckedAt = Start }, Start);
        Wait(1);
        Assert.Null(_queue.Current);
        Assert.Equal([Start], told);

        // Окно открыли заново.
        var next = new ToastQueue(() => false) { CheckTold = Start };
        next.Safe(Closed with { CheckedAt = Start, Damaged = 1 }, Start);
        Assert.Null(next.Current);
    }

    [Fact]
    public void Check_on_request_shows_its_progress_and_result()
    {
        var client = new SafeClient();
        var model = new SafeViewModel(client, () => Start);
        model.Set(Closed);
        Assert.False(model.IsChecking);
        model.Check();
        model.Set(Closed with { Checking = 42 });
        Assert.Contains("42", model.CheckNote);
        model.Check();
        Assert.Equal(["check True", "check False"], client.Calls);

        model.Set(Closed with { CheckProblem = GuardProblem.NoData });
        Assert.Equal(Loc.F("Safe_CheckFailed", SafeText.Problem(GuardProblem.NoData)), model.CheckNote);
        var good = Closed with { CheckedAt = Start, CheckedAll = true };
        model.Set(good);
        var whole = model.CheckNote;
        model.Set(good with { Damaged = 2 });
        Assert.NotEqual(whole, model.CheckNote);
        // Проверка после аварии смотрела не всё, и за полную её не выдаём.
        model.Set(good with { CheckedAll = false });
        Assert.Equal(Loc.T("Safe_CheckNote"), model.CheckNote);
        model.Set(Closed with { Status = SafeStatus.Error });
        Assert.False(model.CanCheck);

        _queue.Safe(good, Start);
        Assert.True(Assert.IsType<SafeCheckedToast>(_queue.Current).Asked);

        // Следующая проверка нашла битый файл: старую карточку меняем, а после закрытия имя с экрана уходит.
        var bad = Open with { CheckedAt = Start.AddMinutes(1), CheckedAll = true, Damaged = 1, DamagedFiles = ["a.txt"] };
        _queue.Safe(bad, Start);
        Wait(1);
        Assert.Equal(["a.txt"], Assert.IsType<SafeCheckedToast>(_queue.Current).Files);
        _queue.Safe(bad with { Status = SafeStatus.Closed, DamagedFiles = [] }, Start);
        Wait(1);
        Assert.Null(_queue.Current);
    }

    [Theory]
    [InlineData("Microsoft Edge|msedge.exe", "Microsoft Edge")]
    [InlineData("Word", "Word")]
    [InlineData("|x.exe", "app")]
    [InlineData(null, "app")]
    public void Program_is_called_by_its_product(string? product, string name) =>
        Assert.Equal(name, SafeText.Name(new(@"C:\x\app.exe", null, product)));

    [Fact]
    public void Only_notepad_gets_a_note_about_its_tabs()
    {
        Assert.Contains(Loc.T("Pin_SafeNotepadNote"), SafeText.AllowNote(@"C:\Program Files\WindowsApps\N\Notepad\Notepad.exe"));
        Assert.Equal(Loc.T("Pin_SafeProgramNote"), SafeText.AllowNote(@"C:\x\notepad++.exe"));
    }

    [Fact]
    public void Warning_comes_two_minutes_before_and_only_when_something_is_being_written()
    {
        var busy = Open with { Busy = [Word] };
        _queue.Safe(busy, Start.AddMinutes(12));
        Assert.Null(_queue.Current);
        _queue.Safe(Open, Start.AddMinutes(13.5));
        Assert.Null(_queue.Current);
        // И поверх игры тоже: конца её закрытие не ждёт.
        _busy = true;
        _queue.Safe(busy, Start.AddMinutes(13.6));
        Assert.Equal([Word], Assert.IsType<SafeSoonToast>(_queue.Current).Busy);
        _busy = false;
        _queue.Dismiss();
        _queue.Safe(busy, Start.AddMinutes(13.7));
        Wait(1);
        Assert.Null(_queue.Current);
        // Продлили: о новом сроке предупредим снова.
        var longer = busy with { Until = Start.AddMinutes(30) };
        _queue.Safe(longer, Start.AddMinutes(14));
        Assert.Null(_queue.Current);
        _queue.Safe(longer, Start.AddMinutes(29));
        Assert.IsType<SafeSoonToast>(_queue.Current);
        _queue.Safe(longer with { Until = Start.AddMinutes(45) }, Start.AddMinutes(29.1));
        Assert.Null(_queue.Current);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Safe_that_closed_by_itself_over_open_files_is_mentioned(bool byHand, bool told)
    {
        _queue.Safe(Open with { Busy = [Word] }, Start);
        if (byHand)
            _queue.SafeClosing();
        _busy = true;
        _queue.Safe(Closed with { Status = SafeStatus.Closing }, Start);
        _queue.Safe(Closed, Start);
        Assert.Null(_queue.Current);
        _busy = false;
        Wait(1);
        Assert.Equal(told, _queue.Current is SafeLeftToast);
        _queue.Safe(Open, Start);
        Assert.Null(_queue.Current);
    }

    [Fact]
    public void Program_asks_once_per_opening()
    {
        _queue.SafeKnocked(new(Word.Program, "Microsoft Corporation"));
        _queue.Safe(Open, Start);
        Assert.Null(_queue.Current);
        _queue.SafeKnocked(new(Word.Program, "Microsoft Corporation"));
        Assert.Equal(Word.Program, Assert.IsType<SafeProgramToast>(_queue.Current).Exe);
        _queue.Safe(Open with { Programs = [new(Word.Program, "Microsoft Corporation", null)] }, Start);
        Assert.Null(_queue.Current);
        _queue.SafeKnocked(new(Word.Program));
        Wait(1);
        Assert.Null(_queue.Current);
        _queue.Safe(Closed, Start);
        _queue.Safe(Open, Start);
        _queue.SafeKnocked(new(Word.Program));
        Assert.IsType<SafeProgramToast>(_queue.Current);
    }

    [Fact]
    public void Interpreter_gets_no_button()
    {
        Assert.Empty(ToastView.For(new SafeProgramToast(@"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", "Microsoft Windows")).Buttons);
        Assert.Single(ToastView.For(new SafeProgramToast(Word.Program, null)).Buttons);
        Assert.Empty(ToastView.For(new SafeProgramToast(Word.Program, null, SafeProblem.Unsigned)).Buttons);
        Assert.Empty(ToastView.For(new SafeProgramToast(@"C:\Tools\Notes.exe", "Python", SafeProblem.Runner)).Buttons);
    }

    [Fact]
    public void Failure_is_told_once_if_it_does_not_mend_itself()
    {
        var broken = Closed with { Status = SafeStatus.Error, Problem = GuardProblem.NoData };
        _queue.Safe(broken, Start);
        Assert.Null(_queue.Current);
        _clock += ToastQueue.RepairTime;
        _queue.Safe(broken, Start);
        Assert.IsType<SafeFailedToast>(_queue.Current);
        _queue.Dismiss();
        _clock += ToastQueue.RepairTime;
        _queue.Safe(broken, Start);
        Wait(1);
        Assert.Null(_queue.Current);
        _queue.Safe(Closed, Start);
        _queue.Safe(broken, Start);
        _clock += ToastQueue.RepairTime;
        _queue.Safe(broken, Start);
        Assert.IsType<SafeFailedToast>(_queue.Current);
        _queue.Safe(Closed, Start);
        Assert.Null(_queue.Current);
    }

    [Fact]
    public void Forged_request_an_hour_later_is_not_a_repeat()
    {
        SelfEvent Forged() => new() { Id = Guid.NewGuid(), Time = Start, LastTime = Start, Kind = SelfEventKind.Forged };
        _queue.Self(Forged(), true);
        Wait(16);
        Assert.Null(_queue.Current);
        _clock += TimeSpan.FromHours(1);
        _queue.Self(Forged(), true);
        Assert.IsType<SelfToast>(_queue.Current);
    }
}

[Collection("Loc")]
public class SafeViewTests
{
    private DateTimeOffset _now = Samples.Start;
    private readonly SafeClient _client = new();
    private readonly SafeViewModel _safe;
    private static readonly SafeInfo Closed = new(SafeStatus.Closed, @"C:\Users\demo\Сейф", @"D:\s");

    public SafeViewTests()
    {
        Loc.Use("ru");
        _safe = new(_client, () => _now);
    }

    [Fact]
    public void Row_and_menu_follow_the_safe()
    {
        Assert.False(_safe.IsVisible);
        Assert.Null(_safe.MenuText);
        var wishes = new List<SafeWish>();
        _safe.Asked += wishes.Add;
        _safe.Set(SafeInfo.None);
        Assert.Equal((true, false, "Создать сейф…"), (_safe.CanCreate, _safe.CanOpen, _safe.MenuText));
        _safe.Menu();
        _safe.Set(Closed);
        Assert.Equal((false, true, "Открыть сейф…", ""), (_safe.CanCreate, _safe.CanOpen, _safe.MenuText, _safe.TrayText));
        _safe.Menu();
        Assert.Equal([SafeWish.Create, SafeWish.Open], wishes);

        _safe.Set(Closed with { Status = SafeStatus.Open, Until = _now.AddMinutes(12) });
        var until = SafeViewModel.Clock(_now.AddMinutes(12));
        Assert.Equal($"открыт до {until}, ещё 12 мин", _safe.StateText);
        Assert.Equal($"Закрыть сейф, открыт до {until}", _safe.MenuText);
        Assert.False(_safe.IsLastMinutes);
        _now = _now.AddMinutes(10.5);
        Assert.Equal($"открыт до {until}, ещё 2 мин", _safe.StateText);
        Assert.True(_safe.IsLastMinutes);
        var closing = 0;
        _safe.Closing += () => closing++;
        _safe.Menu();
        Assert.Equal((1, "close"), (closing, _client.Calls.Single()));

        _safe.Set(Closed with { Status = SafeStatus.Open });
        Assert.Equal(("открыт до блокировки экрана", false, false), (_safe.StateText, _safe.CanExtend, _safe.IsLastMinutes));
        _safe.Set(null);
        Assert.False(_safe.IsVisible);
    }

    [Fact]
    public void Extending_past_the_limit_asks_for_the_pin()
    {
        SafeWish? wish = null;
        _safe.Asked += w => wish = w;
        _safe.Set(Closed with { Status = SafeStatus.Open, Until = _now.AddMinutes(1) });
        _safe.Extend();
        Assert.Null(wish);
        _client.Answer = new(new(PinOutcome.Ok), SafeProblem.Limit);
        _safe.Extend();
        Assert.Equal((SafeWish.Open, false), (wish, _safe.HasMessage));
        _client.Answer = SafeResult.Unavailable;
        _safe.Extend();
        Assert.True(_safe.HasMessage);
    }

    [Fact]
    public void Every_reason_has_its_own_words()
    {
        var reasons = typeof(SafeProblem).GetFields().Select(f => (string)f.GetRawConstantValue()!)
            .Concat([GuardProblem.BadDisk, GuardProblem.NoData, GuardProblem.NoDriver, GuardProblem.NotSaved, GuardProblem.Unknown]).ToArray();
        Assert.All(reasons, r => Assert.NotEqual(r, SafeText.Problem(r)));
        Assert.Equal(reasons.Length, reasons.Select(SafeText.Problem).Distinct().Count());
    }
}

public sealed class SafeFolderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("pawsoff").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Make(string name, params string[] files)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        foreach (var file in files)
            File.WriteAllText(Path.Combine(folder, file), "x");
        return folder;
    }

    [Fact]
    public void New_safe_never_takes_a_folder_with_files_or_a_whole_drive()
    {
        var (empty, full) = (Make("empty"), Make("full", "a.txt"));
        Assert.Equal(empty, SafeFolders.PlaceIn(empty, "safe"));
        Assert.Equal(Path.Combine(full, "safe"), SafeFolders.PlaceIn(full, "safe"));
        Make(@"full\safe");
        Assert.Equal(Path.Combine(full, "safe 2"), SafeFolders.PlaceIn(full, "safe"));
        Assert.StartsWith(@"C:\no such name", SafeFolders.PlaceIn(@"C:\", "no such name"));
    }

    [Theory]
    [InlineData(@"C:\Users\demo\Сейф\", true)]
    [InlineData(@"::{7D2B6A54-0C0E-4E0B-9C1B-5B1F5C6F0A3E}", true)]
    [InlineData(@"C:\Users\demo\Сейф 2", false)]
    [InlineData(@"::{20D04FE0-3AEA-1069-A2D8-08002B30309D}", false)]
    public void Explorer_window_shows_the_safe_by_path_or_by_link(string shown, bool same) =>
        Assert.Equal(same, Explorer.IsSame(shown, @"C:\Users\demo\сейф"));

    [Fact]
    public void Old_safe_is_found_by_its_two_files()
    {
        Make("half", SafeKey.FileName);
        Assert.Null(SafeFolders.FindOld([_root, Path.Combine(_root, "missing")]));
        var other = Make("cryptomator", SafeKey.FileName, SafeKey.ConfigName);
        Assert.Null(SafeFolders.FindOld([_root]));
        Assert.Equal(other, SafeFolders.SafeIn(other));
        var safe = Make("old", SafeKey.FileName, SafeKey.ConfigName, SafeInfo.ReadMe);
        Assert.Equal(safe, SafeFolders.FindOld([Path.Combine(_root, "missing"), _root]));
        Assert.Equal(safe, SafeFolders.SafeIn(safe));
    }
}

public sealed class SidebarLinkTests : IDisposable
{
    private readonly string _root = @"Software\PawsOffTest-" + Guid.NewGuid().ToString("N");

    public void Dispose() => Registry.CurrentUser.DeleteSubKeyTree(_root, throwOnMissingSubKey: false);

    [Fact]
    public void Redirected_link_is_put_back_and_removed_link_leaves_nothing()
    {
        var link = new SidebarLink(_root);
        Assert.False(link.Sync(null, "Сейф", "i"));
        Assert.True(link.Sync(@"C:\Users\demo\Сейф", "Сейф", "i"));
        Assert.False(link.Sync(@"C:\Users\demo\Сейф", "Сейф", "i"));

        var clsid = Registry.CurrentUser.OpenSubKey(_root + @"\Classes\CLSID")!.GetSubKeyNames().Single();
        var bag = $@"{_root}\Classes\CLSID\{clsid}\Instance\InitPropertyBag";
        using (var key = Registry.CurrentUser.OpenSubKey(bag, writable: true)!)
            key.SetValue("TargetFolderPath", @"C:\thief");
        Assert.True(link.Sync(@"C:\Users\demo\Сейф", "Сейф", "i"));
        using (var key = Registry.CurrentUser.OpenSubKey(bag)!)
            Assert.Equal(@"C:\Users\demo\Сейф", key.GetValue("TargetFolderPath"));

        Assert.True(link.Sync(null, "Сейф", "i"));
        Assert.Empty(Registry.CurrentUser.OpenSubKey(_root + @"\Classes\CLSID")!.GetSubKeyNames());
        Assert.Empty(Registry.CurrentUser.OpenSubKey(_root + @"\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel")!.GetValueNames());
        Assert.False(link.Sync(null, "Сейф", "i"));
    }

    [Fact]
    public void Menu_package_matches_its_manifest()
    {
        var folder = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(folder, "PawsOff.slnx")))
            folder = Path.GetDirectoryName(folder)!;
        var manifest = File.ReadAllText(Path.Combine(folder, "src", "PawsOff.Menu", "AppxManifest.xml"));
        Assert.Contains($"<Identity Name=\"{MenuPackage.Name}\" ", manifest);
        Assert.Contains($" Version=\"{MenuPackage.Version}\" ", manifest);
        Assert.Contains(@"-Path 'C:\it''s\a’’b.msix' -ExternalLocation 'C:\it''s' ", MenuPackage.Arguments(@"C:\w", @"C:\it's\a’b.msix", @"C:\it's")[^1]);
    }

    [Fact]
    public void Menu_item_is_put_back_and_leaves_nothing()
    {
        var menu = new SafeMenu(_root);
        Assert.False(menu.Sync(null, "", ""));
        Assert.True(menu.Sync(@"C:\P\app.exe", "Убрать", "i"));
        Assert.False(menu.Sync(@"C:\P\app.exe", "Убрать", "i"));
        var server = $@"{_root}\Classes\CLSID\{SafeMenu.Id}\LocalServer32";
        using (var key = Registry.CurrentUser.OpenSubKey(server, writable: true)!)
            key.SetValue("", @"C:\thief.exe");
        Assert.True(menu.Sync(@"C:\P\app.exe", "Убрать", "i"));
        using (var key = Registry.CurrentUser.OpenSubKey(server)!)
            Assert.Equal("\"C:\\P\\app.exe\" --take", key.GetValue(""));
        Assert.True(menu.Sync(null, "", ""));
        Assert.Empty(Registry.CurrentUser.OpenSubKey(_root + @"\Classes\CLSID")!.GetSubKeyNames());
        Assert.Empty(Registry.CurrentUser.OpenSubKey(_root + @"\Classes\AllFilesystemObjects\shell")!.GetSubKeyNames());
    }
}
