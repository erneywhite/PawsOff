using System.Collections;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PawsOff.App;
using PawsOff.App.Backend;
using PawsOff.App.ViewModels;
using PawsOff.App.Views;
using PawsOff.Core;
using PawsOff.Core.Catalog;
using PawsOff.Hosting;
using PawsOff.Service;

namespace PawsOff.Tests;

[Collection("Loc")]
public class ResourceTests
{
    private static Dictionary<string, string> Strings(CultureInfo culture) =>
        Loc.Resources.GetResourceSet(culture, createIfNotExists: true, tryParents: false)!
            .Cast<DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string)e.Value!);

    [Fact]
    public void Russian_and_english_have_the_same_keys_and_placeholders()
    {
        var english = Strings(CultureInfo.InvariantCulture);
        var russian = Strings(CultureInfo.GetCultureInfo("ru"));
        static string Holes(string s) => string.Concat(
            System.Text.RegularExpressions.Regex.Matches(s, @"\{\d\}").Select(m => m.Value).Order());

        Assert.Equal(english.Keys.Order(), russian.Keys.Order());
        Assert.All(english.Keys, key => Assert.Equal(Holes(english[key]), Holes(russian[key])));
    }

    [Fact]
    public void Every_enum_shown_in_the_ui_has_a_string()
    {
        var english = Strings(CultureInfo.InvariantCulture);
        var keys = Enum.GetNames<ProtectionStatus>().Select(n => "Protection_" + n)
            .Concat(Enum.GetNames<ProgramKind>().SelectMany(n => new[] { "Risk_" + n, "Steal_" + n }))
            .Concat(Enum.GetNames<OpState>().Select(n => "Op_" + n)).Concat(Enum.GetNames<WizardStep>().Where(n => n != "Guard").Select(n => "Wiz_" + n))
            .Concat(Enum.GetNames<SelfEventKind>().SelectMany(n => new[] { "Self_" + n, "SelfAnswer_" + n })).Concat(["Self_KilledBy", "Self_WindowKilledBy", "Self_ByUnknown"])
            .Concat(GuardProblem.All.Select(n => "Problem_" + n)).Concat(Enum.GetNames<ProtectionLevel>().Select(n => "Level_" + n))
            .Concat(Enum.GetNames<UserDecision>().Select(n => "Decision_" + n));

        Assert.All(keys, key => Assert.Contains(key, english.Keys));
    }
}

public class ServiceOptionsTests
{
    [Fact]
    public void Real_service_ignores_paths_from_the_command_line()
    {
        var options = ServiceOptions.Parse(["--app", @"C:\evil.exe", "--data", @"C:\x"]);

        Assert.EndsWith("PawsOff.App.exe", options.AppPath);
        Assert.NotEqual(@"C:\x", options.DataDirectory);
    }

    [Fact]
    public void Console_mode_reads_keys()
    {
        var options = ServiceOptions.Parse(["--console", "--demo-interval", "5", "--pipe", "p"]);

        Assert.Null(options.Error);
        Assert.Equal(TimeSpan.FromSeconds(5), options.DemoInterval);
        Assert.Equal("p", options.PipeName);
        Assert.NotNull(ServiceOptions.Parse(["--console", "--nope"]).Error);
    }
}

/// <summary>
/// Окна создаются и раскладываются без показа на экране: так ловятся ошибки разметки и ресурсов.
/// С переменной PAWSOFF_RENDER=папка тест сохраняет их картинки.
/// </summary>
[Collection("Loc")]
public class WindowTests
{
    [Fact]
    public void Windows_load_with_data() => OnStaThread(() =>
    {
        // В приложении это делает сам WPF: без него продолжения await уходят в чужой поток.
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var application = Application.Current ?? new Application();
        foreach (var name in new[] { "Look.Dark", "Look" })
            application.Resources.MergedDictionaries.Add(Dictionary(name));
        Loc.Use("ru");
        PinMarkLine.Set(37);
        // Приложение WPF в процессе одно, поэтому части делятся между процессами переменной, а без неё идут подряд.
        var part = Environment.GetEnvironmentVariable("PAWSOFF_PART");
        if (part is null or ['w', ..])
            Wizard(application, part is null ? null : part[^1] - '0');
        // Без программы, которая объявила бы масштаб, WPF измеряет шрифт первым маленьким окном и падает. Большое его разогревает.
        if (part is "moves" or "toasts" or "setup")
            Render(new MainWindow(new MainViewModel(true, new AppSettings(), _ => { }, _ => { })), "warm-" + part);
        if (part is null or "setup")
            Setup(application);
        if (part is null or "moves")
            Moves(application);
        if (part is null or "toasts")
            Toasts(application);
        if (part is not (null or "main"))
            return;

        application.Resources.MergedDictionaries[0] = Dictionary("Look.Dark");
        var guard = new DemoGuard();
        var aggregator = new DenialAggregator();
        DenialEvent entry = null!;
        guard.Denied += a => entry = aggregator.Add(a).Event;
        guard.Emit();

        var main = new MainViewModel(true, new AppSettings(), _ => { }, _ => { });
        main.Reset(guard.Programs, guard.Settings);
        main.Update(entry);
        guard.Emit();
        main.Update(entry);
        guard.Emit();
        main.Update(entry);
        main.Selected = main.Journal[0];
        var alert = new AlertViewModel((_, _) => Task.FromResult(GuardActionResult.Ok), main.Text);
        alert.Update(entry);

        ProgramList List(DemoGuard from, params string[] skipped)
        {
            var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            var registry = new ProgramRegistry(from, path, _ => PawsOff.App.Backend.LocalGuardClient.DemoPrograms());
            foreach (var id in skipped)
                registry.Skip("u", [registry.Get("u", false).Programs.First(p => p.Id.StartsWith(id, StringComparison.Ordinal)).Id]);
            File.Delete(path);
            return registry.Get("u", false);
        }

        main.SetDecoys(guard.Decoys);
        main.SetPrograms(List(guard));
        var mainWindow = new MainWindow(main);
        var tabs = (System.Windows.Controls.TabControl)mainWindow.FindName("Tabs");
        for (var i = 0; i < tabs.Items.Count; i++)
        {
            tabs.SelectedIndex = i;
            Render(mainWindow, "main" + i);
        }

        Assert.Equal(main.StateText, System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(tabs).GetName());
        tabs.SelectedIndex = 2;
        main.Selected = main.Journal[1];
        Render(mainWindow, "journal-few");

        foreach (var kind in Enum.GetValues<SelfEventKind>())
            main.UpdateSelf(new SelfEvent { Id = Guid.NewGuid(), Time = Samples.Start.AddMinutes((int)kind), LastTime = Samples.Start.AddMinutes((int)kind), Kind = kind, Count = 1 + (int)kind % 4,
                By = kind is SelfEventKind.Killed or SelfEventKind.WindowKilled ? new(@"C:\Windows\System32\taskkill.exe", @"C:\Windows\System32\cmd.exe", "User") : null });
        Assert.Equal(Loc.T("Self_" + Enum.GetValues<SelfEventKind>()[^1]), main.Self[0].What);
        var again = new SelfEvent { Id = main.Self[^1].Id, Time = Samples.Start, LastTime = Samples.Start.AddHours(1), Kind = SelfEventKind.WrongPin, Count = 2 };
        main.UpdateSelf(again);
        Assert.Equal((again.Id, "2", Enum.GetValues<SelfEventKind>().Length), (main.Self[0].Id, main.Self[0].Count, main.Self.Count));
        main.JournalView = MainViewModel.SelfView;
        Render(mainWindow, "journal-self");
        main.JournalView = MainViewModel.QuarantineView;
        Render(mainWindow, "quarantine-empty");
        main.Quarantine.Set(DemoQuarantine.Samples(Samples.Start.AddDays(10)));
        main.Quarantine.Selected = main.Quarantine.Rows[0];
        Render(mainWindow, "quarantine");
        _ = main.Quarantine.DeleteAsync();
        Render(mainWindow, "quarantine-sure");
        // Ноутбук 1366x768 с масштабом 150 %: кнопки остаются на виду, подробности прокручиваются.
        var usual = (mainWindow.Width, mainWindow.Height);
        (mainWindow.Width, mainWindow.Height) = (900, 480);
        Render(mainWindow, "quarantine-low");
        var root = (FrameworkElement)mainWindow.Content;
        foreach (var name in new[] { "ReturnButton", "DeleteButton" })
        {
            var button = (FrameworkElement)mainWindow.FindName(name);
            Assert.True(button.TranslatePoint(new(0, button.ActualHeight), root).Y <= 480, name);
        }

        (mainWindow.Width, mainWindow.Height) = usual;
        main.Quarantine.Selected = main.Quarantine.Rows[2];
        Render(mainWindow, "quarantine-back");
        Render(new PinWindow(new PinClient(), PinWindow.Purpose.Return, back: new("a", "mod_manager.exe", null, @"C:\Users\demo\Downloads", Calm: true, _ => { })), "pin-return-calm");

        var one = new ProtectedProgramState("telegram", "Telegram", ProgramKind.Telegram, ProtectionStatus.Protected, @"C:\data", null, null);
        var two = one with { Id = "discord", Name = "Discord", Status = ProtectionStatus.Off };
        var live = new MainViewModel(false, new AppSettings(), _ => { }, _ => { });
        var liveWindow = new MainWindow(live);
        // Экран «Программы» в разных положениях.
        var demo = new DemoGuard();
        foreach (var id in new[] { "discord", "browsers" })
            demo.Remove(id);
        var page = new MainViewModel(true, new AppSettings(), _ => { }, _ => { });
        page.Reset(demo.Programs, demo.Settings);
        page.SetPrograms(List(demo));
        var pageWindow = new MainWindow(page);
        ((System.Windows.Controls.TabControl)pageWindow.FindName("Tabs")).SelectedIndex = 1;
        Assert.Equal("New", page.State);
        var copy = page.Catalog.Undecided.Single();
        Assert.Contains("D:", copy.Name);
        page.Catalog.Select(copy.Id);
        Render(pageWindow, "programs-new");
        page.Catalog.Select("telegram");
        page.Catalog.Mark("telegram");
        Render(pageWindow, "programs-marked");
        page.SetPrograms(List(demo, "telegram-"));
        page.Catalog.Mark("telegram");
        page.Catalog.GuardAsync("telegram").Wait();
        Assert.Equal("On", page.State);
        Render(pageWindow, "programs-guarded");
        page.UpdateProgram(demo.Programs[0] with { NewPlugins = [new(@"C:\p\new-plugin.dll", "A1")], Plugins = [@"C:\p\obs-teleport.dll"] });
        Assert.True(page.Catalog.Page!.HasPlugin);
        Render(pageWindow, "programs-plugin");
        var moved = new MainViewModel(false, new AppSettings(), _ => { }, _ => { })
        {
            Catalog = new ProgramsViewModel(discord: () => new(true, "2.0.102170", false, true, true)),
        };
        ProgramCard Card(string id, string name) => new(id, name, ProgramKind.Discord, ProtectionLevel.Must, true, false, "Discord Inc.", @"C:\d\Discord.exe", [@"C:\d\" + id], null, ProgramChoice.Guard, null);
        ProtectedProgramState Closed(string id, string name) => new(id, name, ProgramKind.Discord, ProtectionStatus.Protected, @"C:\d\" + id, "Discord Inc.", null) { Leftovers = true, HasLogin = true };
        ProtectedProgramState[] closed = [Closed("discord", "Discord"), Closed("discord-phoenix", "Discord Phoenix")];
        moved.Reset(closed, new());
        moved.SetPrograms(new([Card("discord", "Discord"), Card("discord-phoenix", "Discord Phoenix")], [], closed));
        moved.Catalog.Select("discord");
        Assert.True(moved.Catalog.Page!.HasClear);
        var movedWindow = new MainWindow(moved);
        ((System.Windows.Controls.TabControl)movedWindow.FindName("Tabs")).SelectedIndex = 1;
        Render(movedWindow, "programs-clear");
        page.UpdateProgram(demo.Programs[0]);
        Assert.False(page.Catalog.Page!.HasPlugin);
        page.UpdateProgram(demo.Programs[0] with { Status = ProtectionStatus.Off, Problem = GuardProblem.Running });
        Assert.Equal("Setup", page.State);
        Render(pageWindow, "programs-waits");
        var hidden = new MainViewModel(true, new AppSettings(), _ => { }, _ => { }) { Catalog = new ProgramsViewModel(restart: new Background()) };
        HiddenProgramTests.Load(hidden.Catalog, open: true);
        Task.Run(hidden.Catalog.LookAsync).GetAwaiter().GetResult();
        Assert.True(hidden.Catalog.Page!.HasRestart);
        var hiddenWindow = new MainWindow(hidden);
        ((System.Windows.Controls.TabControl)hiddenWindow.FindName("Tabs")).SelectedIndex = 1;
        Render(hiddenWindow, "programs-hidden");
        page.Catalog.Select("chrome");
        Render(pageWindow, "programs-soon");
        // Браузеры не из каталога: с подписью, без неё в Program Files и без неё в профиле.
        ProgramCard Fork(string name, bool ready, string? publisher, string exe, ProgramChoice choice) => new("chromium-fork-" + name, name, ProgramKind.Browser, ProtectionLevel.Must, ready, false,
            publisher, exe, [@"C:\Users\demo\AppData\Local\" + name + @"\User Data"], null, choice, null);
        var forked = new MainViewModel(true, new AppSettings(), _ => { }, _ => { });
        var forkWindow = new MainWindow(forked);
        forked.Reset([], demo.Settings);
        forked.SetPrograms(new([Fork("Waterfox", true, "BrowserWorks Ltd", @"C:\Program Files\Waterfox\waterfox.exe", ProgramChoice.Undecided), Fork("Chromium", true, null, @"C:\Program Files\Chromium\Application\chrome.exe", ProgramChoice.Guard),
            Fork("Thorium", false, null, @"C:\Users\demo\AppData\Local\Thorium\Application\thorium.exe", ProgramChoice.Undecided)], [], []));
        ((System.Windows.Controls.TabControl)forkWindow.FindName("Tabs")).SelectedIndex = 1;
        foreach (var name in new[] { "Waterfox", "Chromium", "Thorium" })
        {
            forked.Catalog.Select("chromium-fork-" + name);
            Assert.Contains(forked.Catalog.Page!.Facts, f => f.Value == Loc.T("Risk_Browser"));
            Render(forkWindow, "fork-" + name);
        }

        page.Catalog.Toggle("Unknown");
        page.Catalog.Select(page.Catalog.Rows.OfType<ItemRow>().Last().Id);
        Render(pageWindow, "programs-unknown");
        page.Catalog.ShowRefusals();
        Render(pageWindow, "programs-refusals");
        // Вернули под охрану и отказались снова: строка должна появиться опять.
        page.SetPrograms(List(demo));
        Render(pageWindow, "programs-refusals-empty");
        page.SetPrograms(List(demo, "telegram-"));
        Render(pageWindow, "programs-refusals-again");
        Assert.Single(page.Catalog.Skipped);
        var about = new AboutWindow();
        Render(about, "about");
        ((System.Windows.Controls.Button)about.FindName("Licenses")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Render(about, "about-licenses");

        foreach (var (state, programs) in new (string, ProtectedProgramState[])[]
            { ("On", [one]), ("Partial", [one, two]), ("Off", [two]), ("Empty", []), ("NoLink", [one]) })
        {
            live.SetConnected(state != "NoLink");
            live.Reset(programs, guard.Settings);
            Assert.Equal(state, live.State);
            Render(liveWindow, "state-" + state);
            foreach (var language in new[] { "en", "ru" })
            foreach (var text in new[] { "On", "New", "Pending", "Partial", "Off", "Setup", "Empty", "NoLink" })
            {
                Loc.Use(language);
                var label = new System.Windows.Controls.TextBlock { FontFamily = (FontFamily)application.FindResource("Look.Font"), FontSize = 12, FontWeight = FontWeights.SemiBold, Text = Loc.T("State_" + text) };
                label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Assert.True(label.DesiredSize.Width <= 192, $"Надпись не влезает в шапку: {label.Text}, {label.DesiredSize.Width:0}");
            }
        }

        Render(new AlertWindow(alert, () => null), "alert");
        foreach (var purpose in Enum.GetValues<PinWindow.Purpose>())
            Render(new PinWindow(new PinClient(), purpose), "pin-" + purpose);
        Render(new PinWindow(new PinClient(), PinWindow.Purpose.Skip, [new("a", "Telegram Desktop")]), "pin-skip-one");
        foreach (var field in new[] { "Old", "New", "Again" })
        {
            var paste = new DataObjectPastingEventArgs(new DataObject("4071"), false, DataFormats.UnicodeText);
            ((UIElement)new PinWindow(new PinClient(), PinWindow.Purpose.Change).FindName(field)).RaiseEvent(paste);
            Assert.True(paste.CommandCancelled, field);
        }

        Render(new PinWindow(new PinClient(), PinWindow.Purpose.Skip, [.. Enumerable.Range(1, 6).Select(i => new SkipItem("p" + i, "Program " + i))]), "pin-skip-many");
        // Через Hello: поля PIN нет, пауза после неверных PIN не мешает, ссылка возвращает прежнее окно.
        foreach (var purpose in new[] { PinWindow.Purpose.Safe, PinWindow.Purpose.Exit, PinWindow.Purpose.SafeForget })
        {
            var client = new PinClient();
            ((SafeClient)client.Safe).HelloOn = true;
            var window = new PinWindow(client, purpose);
            Assert.False(((UIElement)window.FindName("OldPanel")).IsVisible);
            Assert.Equal(Visibility.Collapsed, ((UIElement)window.FindName("OldPanel")).Visibility);
            Render(window, "pin-hello-" + purpose);
            var line = (HelloLine)window.FindName("Hello");
            ((System.Windows.Controls.Button)line.Content).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Assert.Equal(Visibility.Visible, ((UIElement)window.FindName("OldPanel")).Visibility);
            Render(window, "pin-hello-back-" + purpose);
        }

        foreach (var (outcome, name) in new[] { (PinOutcome.HelloRefused, "refused"), (PinOutcome.HelloBusy, "busy"), (PinOutcome.HelloGone, "gone") })
        {
            var client = new PinClient();
            var safe = (SafeClient)client.Safe;
            (safe.HelloOn, safe.Answer) = (true, new(new PinResult(outcome)));
            var window = new PinWindow(client, PinWindow.Purpose.Safe);
            Press(window);
            Assert.False(window.Done);
            Assert.Equal(outcome == PinOutcome.HelloGone ? Visibility.Visible : Visibility.Collapsed, ((UIElement)window.FindName("OldPanel")).Visibility);
            Assert.True(((UIElement)window.FindName("Ok")).IsEnabled);
            Render(window, "pin-hello-" + name);
        }

        var locked = new PinWindow(new PinClient(), PinWindow.Purpose.Exit);
        Press(locked);
        Render(locked, "pin-locked");
        var key = new PinWindow(new PinClient(), PinWindow.Purpose.NewKey);
        Press(key);
        Render(key, "pin-key");
        Press(key);
        Render(key, "pin-group");

        Assert.Equal("cmd /c \"C:\\Program Files\\PawsOff\\PawsOff.Service.exe\" --recover", EmergencyCommand.For(@"C:\Program Files\PawsOff"));

        // Все признаки, длинные имена и маленький экран: середина должна прокручиваться.
        var temp = @"C:\Users\demo\AppData\Local\Temp\Photoshop 2027 v28.1 x64 Multilingual\Disable antivirus first\";
        ProcessInfo Parent(string path) => new(10, entry.Time, path, null);
        var full = entry with
        {
            Id = Guid.NewGuid(),
            Process = entry.Process with { ImagePath = temp + "svchost_update_helper_x64.exe" },
            Ancestry = [Parent(@"C:\Windows\powershell.exe"), Parent(temp + "crack.exe"), Parent(@"C:\WinRAR.exe"), Parent(@"C:\Windows\explorer.exe")],
            Connections = ["203.0.113.44:443", "198.51.100.7:443", "198.51.100.23:8080"],
        };
        var few = entry with
        {
            Id = Guid.NewGuid(),
            Process = entry.Process with { ImagePath = @"C:\Tools\helper.exe" },
            FirstSeen = entry.Time.AddDays(-30),
            Files = [entry.Files[^1]],
        };
        var bait = few with
        {
            Id = Guid.NewGuid(), Reason = DenialReason.Decoy, ProgramIds = ["exodus"],
            Process = entry.Process with { ImagePath = @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", Publisher = "Microsoft Windows" },
            Files = [@"C:\Users\demo\AppData\Roaming\Exodus\exodus.wallet\seed.seco"],
            Detail = "powershell -w hidden -c \"Copy-Item $env:APPDATA\\Exodus $env:TEMP\\x -Recurse; Compress-Archive $env:TEMP\\x $env:TEMP\\x.zip\"",
        };
        var killer = few with { Id = Guid.NewGuid(), Reason = DenialReason.KilledGuard, ProgramIds = [DenialAttempt.GuardItself] };
        foreach (var (e, name, height) in new[] { (full, "alert-long", 648.0), (few, "alert-few", 900.0), (killer, "alert-killer", 900.0), (bait, "alert-bait", 900.0) })
        {
            var model = new AlertViewModel((_, _) => Task.FromResult(GuardActionResult.Ok), main.Text);
            model.Update(e);
            Render(new AlertWindow(model, () => null) { MaxHeight = height }, name);
        }

        application.Resources.MergedDictionaries[0] = Dictionary("Look.Light");
        Loc.Use("en");
        Render(new AlertWindow(alert, () => null), "alert-light-en");
        var english = new MainViewModel(true, new AppSettings { Theme = "light" }, _ => { }, _ => { });
        english.Reset([.. guard.Programs, .. Enumerable.Range(1, 9).Select(i => new ProtectedProgramState(
            "p" + i, "Program " + i, ProgramKind.Game, ProtectionStatus.Protected, @"C:\Program Files (x86)\Program " + i + @"\config", "Valve Corp.", null))], guard.Settings);
        for (var i = 0; i < 12; i++)
        {
            guard.Emit();
            english.Update(entry);
        }

        english.Selected = english.Journal[0];
        english.SetPrograms(List(demo));
        var englishWindow = new MainWindow(english);
        for (var i = 0; i < 4; i++)
        {
            ((System.Windows.Controls.TabControl)englishWindow.FindName("Tabs")).SelectedIndex = i;
            Render(englishWindow, "main-light-en" + i);
        }

        ((System.Windows.Controls.TabControl)englishWindow.FindName("Tabs")).SelectedIndex = 1;
        english.Catalog.Toggle("Optional");
        english.Catalog.Select("battlenet");
        Render(englishWindow, "main-light-en-registry");

        Loc.Use("ru");
        StretchWindow(guard, full);
    });

    /// <summary>Алерт о переезде на всех шагах и страница той же программы на вкладке.</summary>
    private static void Moves(Application application)
    {
        var problems = new List<string>();
        foreach (var (theme, language, name) in new[] { ("Dark", "ru", "Telegram Desktop"), ("Light", "en", "Telegram Desktop"), ("Dark", "ru", "SMX Panel Configuration and Update Utility") })
        {
            application.Resources.MergedDictionaries[0] = Dictionary("Look." + theme);
            Loc.Use(language);
            var suffix = $"{language}{(name.Length > 20 ? "-long" : "")}";
            foreach (var step in Enum.GetValues<MoveStep>())
            {
                var model = MoveModelTests.At(step, name);
                Assert.Equal(step, model.Step);
                var window = new MoveWindow(model);
                Render(window, $"move-{suffix}-{step}");
                problems.AddRange(Cut((FrameworkElement)window.Content).Select(text => $"{suffix} {step}: {text}"));
                window.ForceClose();
            }

            LaunchLine Place(LaunchKind kind) => new(kind, "x", () => "", _ => { });
            var consent = new PhoenixWindow([Place(LaunchKind.Autostart), Place(LaunchKind.Link), Place(LaunchKind.Shortcut), Place(LaunchKind.Shortcut)]);
            Render(consent, $"phoenix-{suffix}");
            problems.AddRange(Cut((FrameworkElement)consent.Content).Select(text => $"{suffix} phoenix: {text}"));
            PinRequest[] plugins = [new("obs", "OBS Studio", [new(@"C:\p\obs-teleport.dll", "A1")]), new("obs", "OBS Studio", [new(@"C:\p\obs-teleport.dll", "A1"), new(@"C:\p\" + new string('w', 80) + ".dll", "A2")])];
            for (var i = 0; i < plugins.Length; i++)
            {
                var trust = new PinWindow(new PinClient(), PinWindow.Purpose.Trust, plugins: plugins[i]);
                Render(trust, $"pin-trust-{i}-{suffix}");
                problems.AddRange(Cut((FrameworkElement)trust.Content).Select(text => $"{suffix} trust {i}: {text}"));
            }

            if (name == "Telegram Desktop")
                problems.AddRange(Safes(language));

            foreach (var open in new[] { false, true })
            {
                var main = new MainViewModel(true, new AppSettings(), _ => { }, _ => { });
                var list = MoveModelTests.List(name, open);
                main.Reset(list.Guarded, new GuardSettings());
                main.SetPrograms(list);
                Assert.Equal(open ? "Partial" : "Moved", main.State);
                main.Catalog.ShowTrouble();
                Assert.Equal("new", main.Catalog.Page!.Id);
                var window = new MainWindow(main);
                ((System.Windows.Controls.TabControl)window.FindName("Tabs")).SelectedIndex = 1;
                Render(window, $"move-{suffix}-page{(open ? "-open" : "")}");
            }
        }

        Loc.Use("ru");
        Assert.True(problems.Count == 0, string.Join('\n', problems.Distinct()));
    }

    /// <summary>Все виды уведомлений в обеих темах и на обоих языках, в том числе с длинными именами.</summary>
    private static IEnumerable<string> Safes(string language)
    {
        var problems = new List<string>();
        void Check(Window window, string name)
        {
            Render(window, $"safe-{language}-{name}");
            problems.AddRange(Cut((FrameworkElement)window.Content).Select(text => $"{language} {name}: {text}"));
        }

        var client = new SafeClient();
        var place = @"D:\" + Loc.T("Safe_PlaceName");
        var fresh = new SafeWindow(client, @"C:\Users\demo");
        Check(fresh, "new");
        var ok = (System.Windows.Controls.Button)fresh.FindName("Ok");
        Assert.False(ok.IsEnabled);
        ((System.Windows.Controls.PasswordBox)fresh.FindName("Pin")).Password = "4071";
        ((System.Windows.Controls.TextBox)fresh.FindName("Key")).Text = "7K2M-9XQ4-C0TW-H8VN-3JRA-E5ZD-1BGS";
        Assert.False(ok.IsEnabled);
        ((System.Windows.Controls.TextBox)fresh.FindName("Key")).Text = RecoveryKey.Create();
        Assert.True(ok.IsEnabled);
        client.Answer = new(new(PinOutcome.Ok), SafeProblem.BadPlace);
        ok.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Check(fresh, "new-refused");
        Assert.False(fresh.Done);
        Check(new SafeWindow(client, @"C:\Users\demo", place), "old-fixed");
        ((System.Windows.Controls.Button)fresh.FindName("Turn")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Check(fresh, "old");
        Check(new PinWindow(new PinClient(), PinWindow.Purpose.Safe), "pin");
        Check(new PinWindow(new PinClient(), PinWindow.Purpose.SafeProgram, subject: @"C:\Program Files\LibreOffice\program\soffice.bin"), "pin-program");
        Check(new PinWindow(new PinClient(), PinWindow.Purpose.SafeProgram, publisher: "Microsoft Corporation",
            subject: @"C:\Program Files\WindowsApps\Microsoft.WindowsNotepad_11.2609.11.0_x64__8wekyb3d8bbwe\Notepad\Notepad.exe"), "pin-notepad");
        Check(new PinWindow(new PinClient(), PinWindow.Purpose.SafeForget, subject: place), "pin-forget");

        var moving = new SafeViewModel(client);
        SafeMoveWindow Mover(SafeStatus status, bool first, params string[] files)
        {
            moving.Set(new(status, @"C:\Users\demo\" + Loc.T("Safe_Folder"), place));
            var (good, refused) = SafeMover.Sort(files, []);
            return new(moving, client, good, refused, first);
        }

        var six = Enumerable.Range(1, 6).Select(i => $@"C:\x\{new string('w', i * 12)}.pdf").ToArray();
        Check(Mover(SafeStatus.Closed, true, six), "move-ask-first");
        Check(Mover(SafeStatus.Open, false, six[0]), "move-ask-open");
        client.HelloOn = true;
        var asks = Mover(SafeStatus.Closed, false, six[0]);
        Check(asks, "move-hello");
        Assert.True(((UIElement)asks.FindName("Ok")).IsEnabled);
        Assert.Equal(Visibility.Collapsed, ((UIElement)asks.FindName("PinPanel")).Visibility);
        client.HelloOn = false;
        var run = Mover(SafeStatus.Open, false, six[0]);
        run.ShowRunning(six[1][5..], 0.42);
        Check(run, "move-run");
        run.Over(new(1, [], [], SafeMoveStop.None));
        Check(run, "move-done");
        run = Mover(SafeStatus.Open, false, six);
        run.Over(new(12, [], [.. Enum.GetValues<SafeMoveTrouble>().Take(4).Select((kind, i) => new SafeMoveProblem(six[i], kind))], SafeMoveStop.Safe));
        Check(run, "move-part");
        run = Mover(SafeStatus.Open, false, six);
        run.Over(new(0, [], [.. Enum.GetValues<SafeMoveTrouble>().TakeLast(5).Select((kind, i) => new SafeMoveProblem(six[i], kind))], SafeMoveStop.None));
        Check(run, "move-none");
        Check(Mover(SafeStatus.Closed, true, @"C:\Windows"), "move-refused");
        moving.Set(new(SafeStatus.Closed, @"C:\Users\demo\" + Loc.T("Safe_Folder"), place));
        SafeLeaveWindow Leave() => new(moving, client, @"C:\Users\demo\" + Loc.T("SafeLeave_Folder"));
        var leave = Leave();
        Check(leave, "leave");
        leave.Choose(@"D:\" + new string('w', 90));
        Check(leave, "leave-where");
        client.HelloOn = true;
        var easy = Leave();
        Check(easy, "leave-hello-choice");
        easy.Choose(@"D:\x");
        Check(easy, "leave-hello");
        Assert.True(((UIElement)easy.FindName("Ok")).IsEnabled);
        client.HelloOn = false;
        leave.Choose(place);
        Check(leave, "leave-bad");
        leave.ShowRunning(six[1][5..], 0.42);
        Check(leave, "leave-run");
        // Окно закрыли раньше, чем дошло нажатие: расшифровка без окна пойти не должна.
        leave = Leave();
        leave.Choose(@"D:\x");
        ((System.Windows.Controls.PasswordBox)leave.FindName("Pin")).Password = "4071";
        leave.Show();
        leave.Close();
        client.Calls.Clear();
        ((System.Windows.Controls.Button)leave.FindName("Ok")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Empty(client.Calls);
        leave = Leave();
        leave.Over(new(1234, [], [], SafeMoveStop.None));
        Check(leave, "leave-done");
        leave = Leave();
        leave.Over(new(1234, [], [], SafeMoveStop.None), refusal: SafeText.Problem(SafeProblem.HasFiles));
        Check(leave, "leave-taken");
        leave = Leave();
        leave.Over(new(12, [], [new(six[0], SafeMoveTrouble.Unread), new(six[1], SafeMoveTrouble.Busy)], SafeMoveStop.Full));
        Check(leave, "leave-part");
        SafeDamageWindow Damage() => new(@"C:\x", [.. six.Take(3).Select(f => f[5..])], 5);
        Check(Damage(), "damage");
        var saving = Damage();
        saving.Rescued([new("a", "видео.mp4", SafeDamageWindow.StateOf(new(SafeRescueState.Saved, @"C:\x\видео (спасённое).mp4", 9999, 10000))),
            .. new[] { SafeRescueState.Nothing, SafeRescueState.Full, SafeRescueState.Failed }.Select(s => new SafeDamageRow("b", "файл.zip", SafeDamageWindow.StateOf(new(s)), Again: s != SafeRescueState.Nothing))], true);
        Check(saving, "damage-saved");
        saving = Damage();
        saving.Rescued([new("b", "файл.zip", SafeDamageWindow.StateOf(new(SafeRescueState.Nothing)))], false);
        Check(saving, "damage-not-saved");
        saving = Damage();
        saving.Deleted([]);
        Check(saving, "damage-gone");
        saving = Damage();
        saving.Deleted([new("b", "файл.zip")]);
        Check(saving, "damage-left");

        var now = Samples.Start;
        var closed = new SafeInfo(SafeStatus.Closed, @"C:\Users\demo\" + Loc.T("Safe_Folder"), place)
        {
            Programs = [new(@"C:\Program Files\IrfanView\i_view64.exe", "Irfan Skiljan", "IrfanView"), new(@"C:\p\" + new string('w', 60) + ".exe", null, null)],
        };
        foreach (var (name, info) in new (string, SafeInfo)[]
        {
            ("none", SafeInfo.None), ("closed", closed), ("open", closed with { Status = SafeStatus.Open, Until = now.AddMinutes(12) }),
            ("last", closed with { Status = SafeStatus.Open, Until = now.AddMinutes(1) }), ("lock", closed with { Status = SafeStatus.Open }),
            ("closing", closed with { Status = SafeStatus.Closing, Busy = [new(@"C:\Office\WINWORD.EXE", "report.docx")] }),
            ("error", closed with { Status = SafeStatus.Error, Problem = GuardProblem.NoDriver }),
        })
        {
            var releases = new UpdateViewModel(new DemoReleases(), new(0, 1, 0), () => true, () => null, _ => { });
            var main = new MainViewModel(true, new AppSettings(), _ => { }, _ => { }) { Safe = new(client, () => now), Updates = releases, Health = new(() => [new(PawsOff.Setup.FaultKind.FileMissing, @"Guard\PawsOff.Guard.exe"), new(PawsOff.Setup.FaultKind.ServiceStopped, "PawsOff.Guard")], releases) };
            _ = main.Health.PressAsync();
            while (!main.Health.CanPress)
                Dispatcher.CurrentDispatcher.Invoke(() => Thread.Sleep(1), DispatcherPriority.ContextIdle);
            main.Updates.PressAsync().GetAwaiter().GetResult();
            main.Reset(new DemoGuard().Programs, new GuardSettings());
            main.Safe.Set(info);
            var window = new MainWindow(main) { Width = 900, Height = 560 };
            Check(window, "row-" + name);
            if (name is "open" or "closed")
            {
                main.Safe.Set(info with { Damaged = 12 });
                Check(window, "row-damage-" + name);
                main.Safe.Set(info);
            }

            if (name != "closed")
                continue;
            ((System.Windows.Controls.TabControl)window.FindName("Tabs")).SelectedIndex = 3;
            window.Height = 1250;
            Check(window, "settings");
            main.SetHello(on: true);
            Check(window, "settings-hello");
            main.SetHello(on: false, ready: false);
            Check(window, "settings-hello-missing");
            main.SetHello(ready: true);
            window.Height = 1000;
            main.Safe.Set(info with { CheckedAt = now, CheckedAll = true, Damaged = 12 });
            Check(window, "settings-checked");
            main.Safe.Set(info with { Checking = 42 });
            Check(window, "settings-checking");
        }

        return problems;
    }

    private static void Toasts(Application application)
    {
        static DeniedItem Item(string path, string target, int count) => new(new(path, "Someone"), target, count, Guid.NewGuid());
        var chrome = Item(@"C:\Program Files\Google\Chrome\Application\chrome.exe", "Telegram", 3);
        var strange = Item(@"C:\Temp\" + new string('w', 70) + "-setup.exe", "SMX Panel Configuration and Update Utility", 1234);
        SelfEvent Self(SelfEventKind kind, Culprit? by) => new() { Id = Guid.NewGuid(), Time = Samples.Start, LastTime = Samples.Start, Kind = kind, By = by };
        static KnownModule Plugin(string name) => new(@"C:\ProgramData\obs-studio\plugins\x\bin\64bit\" + name, "A1");
        (string Name, Toast Toast)[] all =
        [
            ("denied", new DeniedToast([chrome], false)),
            ("denied-long", new DeniedToast([strange], false)),
            ("denied-many", new DeniedToast([chrome, strange, chrome with { Target = "Discord", Count = 1 }, strange, strange], false)),
            ("away", new DeniedToast([chrome], true)),
            ("muted", new MutedToast(chrome.Program)),
            ("update", new UpdateToast("0.2.0")),
            ("killed", new SelfToast(Self(SelfEventKind.Killed, new(@"C:\Windows\System32\taskkill.exe", @"C:\Windows\System32\cmd.exe", "User")))),
            ("killed-long", new SelfToast(Self(SelfEventKind.WindowKilled, new(strange.Program.Path, strange.Program.Path, new string('U', 60))))),
            ("killed-unknown", new SelfToast(Self(SelfEventKind.Killed, null))),
            ("killed-broken", new SelfToast(Self(SelfEventKind.Killed, null), true)),
            ("killed-again", new SelfToast(Self(SelfEventKind.Killed, null), true, true)),
            ("pin", new SelfToast(Self(SelfEventKind.PinLocked, null))),
            ("forged", new SelfToast(Self(SelfEventKind.Forged, null))),
            ("failed", new FailedToast(["t"], ["Telegram"], GuardProblem.NoDriver)),
            ("failed-many", new FailedToast(["t", "s"], ["Telegram", strange.Target], null)),
            ("attacks", new SelfToast([new Attack(Self(SelfEventKind.Killed, new(@"C:\Windows\System32\taskkill.exe", null, null)), 3), new Attack(Self(SelfEventKind.Forged, null)), new Attack(Self(SelfEventKind.WindowKilled, new(strange.Program.Path, null, null))), new Attack(Self(SelfEventKind.WrongKey, null))])),
            ("failed-attacks", new FailedToast(["t"], ["Telegram"], GuardProblem.NoDriver) { Attacks = [new Attack(Self(SelfEventKind.Killed, new(@"C:\Windows\System32\taskkill.exe", null, null)), 3), new Attack(Self(SelfEventKind.Forged, null), 40)] }),
            ("still", new StillFailedToast(["t"], ["Telegram"])),
            ("on", new GuardOnToast("Telegram")),
            ("plain", new PlainStartToast(PhoenixStart.Id)),
            ("decoy", new DecoyToast("Exodus")),
            ("safe-soon", new SafeSoonToast(Samples.Start, [new(@"C:\Office\WINWORD.EXE", "report.docx"), new(strange.Program.Path, new string('d', 80) + ".docx")])),
            ("safe-left", new SafeLeftToast([new(@"C:\Office\WINWORD.EXE", @"work\report.docx")])),
            ("safe-whole", new SafeCheckedToast(0, [])),
            ("safe-damaged", new SafeCheckedToast(1, [])),
            ("safe-damaged-list", new SafeCheckedToast(4, ["report.docx", @"photos\" + new string('d', 80) + ".jpg", "a.txt", "b.txt"])),
            ("safe-failed", new SafeFailedToast(GuardProblem.NoData)),
            ("safe-program", new SafeProgramToast(@"C:\Office\WINWORD.EXE", null)),
            ("safe-runner", new SafeProgramToast(@"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", "Microsoft Windows")),
            ("stale", new StaleToast(["firefox"], ["Mozilla Firefox"])),
            ("stale-many", new StaleToast(["firefox", "vivaldi"], ["Mozilla Firefox", "Vivaldi"])),
            ("plugin", new PluginToast("obs", "OBS Studio", [Plugin("obs-teleport.dll")])),
            ("code", new PluginToast("exodus", "Exodus", [new(@"C:\Users\demo\AppData\Local\exodus\app-26.12.14\resources\app.asar", "A1")])),
            ("plugin-many", new PluginToast("obs", "OBS Studio", [Plugin("obs-teleport.dll"), Plugin(new string('w', 60) + ".dll"), Plugin("a.dll"), Plugin("b.dll")])),
        ];
        foreach (var (side, light) in from s in new[] { 16, 20, 24, 32 } from l in new[] { false, true } select (s, l))
        {
            var icon = StateMark.DrawDown(side, light);
            Assert.Equal(side, BitmapFrame.Create(new MemoryStream(icon)).PixelWidth);
            if (Environment.GetEnvironmentVariable("PAWSOFF_RENDER") is { Length: > 0 } folder)
                File.WriteAllBytes(Path.Combine(folder, $"tray-down-{side}{(light ? "-light" : "")}.png"), icon);
        }

        var problems = new List<string>();
        foreach (var (theme, language) in new[] { ("Dark", "ru"), ("Light", "en") })
        {
            application.Resources.MergedDictionaries[0] = Dictionary("Look." + theme);
            Loc.Use(language);
            foreach (var (name, toast) in all)
            {
                // Окно каждый раз новое: у непоказанного раскладка прошлого уведомления остаётся.
                var window = new ToastWindow(new ToastQueue(() => false), (_, _) => { });
                window.Fill(ToastView.For(toast));
                ((ScaleTransform)window.FindName("LifeScale")).ScaleX = name == "denied" ? 1 : 0.6;
                Render(window, $"toast-{language}-{name}");
                problems.AddRange(Cut((FrameworkElement)window.Content).Select(text => $"{language} {name}: {text}"));
                if (((UIElement)window.FindName("Paw")).Visibility == Visibility.Visible)
                {
                    var peek = (TranslateTransform)window.FindName("Peek");
                    foreach (var down in new[] { 25, 50, 76 })
                    {
                        peek.Y = down;
                        Render(window, $"paw-{language}-{name}-{down}");
                        if (IsPainted((FrameworkElement)window.Content, below: (FrameworkElement)window.FindName("Card")))
                            problems.Add($"{language} {name}: лапа видна под карточкой");
                    }
                }

                window.Close();
            }
        }

        Loc.Use("ru");
        Assert.True(problems.Count == 0, string.Join('\n', problems.Distinct()));
    }

    /// <summary>Все шаги мастера: тёмный русский, светлый английский, большое и самое маленькое окно, длинные имена.</summary>
    private static void Wizard(Application application, int? only)
    {
        var problems = new List<string>();
        foreach (var (theme, language, width, height, stretched) in new[]
            { ("Dark", "ru", 960, 640, false), ("Light", "en", 960, 640, false), ("Dark", "ru", 900, 480, true), ("Light", "en", 900, 480, true), ("Light", "ru", 1920, 1080, false) }.Where((_, i) => only is null || i == only))
        {
            application.Resources.MergedDictionaries[0] = Dictionary("Look." + theme);
            Loc.Use(language);
            foreach (var (name, model) in Steps(stretched))
            {
                var main = new MainViewModel(true, new AppSettings(), _ => { }, _ => { }) { NeedsSetup = true };
                main.SetConnected(true);
                var window = new MainWindow(main) { Width = width, Height = height };
                var panel = new WizardPanel(still: true);
                panel.Attach(model);
                var under = (System.Windows.Controls.Border)window.Content;
                ((System.Windows.Controls.Grid)under.Child).Children.Add(panel);
                var shot = $"wizard-{theme}-{language}-{width}{(stretched ? "-long" : "")}-{name}";
                Render(window, shot);
                problems.AddRange(Cut(panel).Select(text => $"{shot}: {text}"));
                panel.Detach();
            }
        }

        Loc.Use("ru");
        Assert.True(problems.Count == 0, string.Join('\n', problems.Distinct()));
    }

    private static IEnumerable<(string Name, WizardViewModel Model)> Steps(bool stretched)
    {
        var word = new string('Ш', 80);
        var list = Demo();
        if (stretched)
        {
            list = list with { Programs = [.. list.Programs.Select(p => p.Id == "telegram" ? p with { Name = word } : p),
                .. Enumerable.Range(0, 3).Select(i => list.Programs[0] with { Id = "x" + i, Name = "SMX Panel Configuration and Update Utility for Professional Workstations " + i, Places = [@"C:\" + word + i] })],
                Others = [.. list.Others, new(word, word, false)] };
        }

        ProgramList Demo()
        {
            var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            var guard = new DemoGuard();
            foreach (var program in guard.Programs)
                guard.Remove(program.Id);
            return new ProgramRegistry(guard, path, _ => PawsOff.App.Backend.LocalGuardClient.DemoPrograms()).Get("u", false);
        }

        (WizardViewModel, TaskCompletionSource<DiskFindings>) New(params string[] running)
        {
            var sweep = new TaskCompletionSource<DiskFindings>();
            WizardViewModel model = null!;
            model = new(new(
                () => model.Load(list),
                (_, progress, _) =>
                {
                    progress.Report(new([("C:", 1), ("D:", 0.48), ("E:", 0)], @"D:\Archive\2019\" + (stretched ? word : "Projects")));
                    return sweep.Task;
                },
                _ => Task.FromResult(GuardActionResult.Ok),
                _ => Task.FromResult(new PinResult(PinOutcome.Ok, RecoveryKey: "7K2M-9XQ4-C0TW-H8VN-3JRA-E5ZD-1BGS")),
                key => Task.FromResult(new PinResult(key.Length > 0 ? PinOutcome.Ok : PinOutcome.Wrong)),
                id =>
                {
                    var open = running.Contains(id);
                    model.UpdateProgram(new(id, id, ProgramKind.Telegram, open ? ProtectionStatus.Off : ProtectionStatus.Protected, "", null, open ? GuardProblem.Running : null));
                    return Task.FromResult(GuardActionResult.Ok);
                },
                (_, _) => Task.FromResult(new PinResult(PinOutcome.Ok)),
                new Stubborn(), new Face()), new Still()) { Pace = TimeSpan.Zero };
            return (model, sweep);
        }

        static void Wait(Func<bool> until)
        {
            for (var clock = System.Diagnostics.Stopwatch.StartNew(); !until() && clock.ElapsedMilliseconds < 5000;)
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            Assert.True(until());
        }

        void ToCheck(WizardViewModel m, TaskCompletionSource<DiskFindings> sweep)
        {
            sweep.TrySetResult(PawsOff.App.Backend.LocalGuardClient.DemoFindings);
            while (m.Step != WizardStep.Check)
            {
                var was = m.Step;
                _ = m.NextAsync("4826", "4826");
                Wait(() => m.Step != was && m.Step != WizardStep.Search);
            }
        }

        var (wizard, search) = New();
        yield return ("0-hello", wizard);
        _ = wizard.NextAsync();
        yield return ("1-consent", wizard);
        wizard.Quit();
        yield return ("1-quit", wizard);
        wizard.Stay();
        _ = wizard.NextAsync();
        Wait(() => wizard.Trail > 0);
        yield return ("2-search", wizard);
        search.SetResult(PawsOff.App.Backend.LocalGuardClient.DemoFindings);
        Wait(() => wizard.Step == WizardStep.Found);
        yield return ("2-found", wizard);
        _ = wizard.NextAsync();
        yield return ("3-choose", wizard);
        foreach (var group in new[] { "Optional", "Unknown", "Harmless" })
            wizard.Toggle(group);
        foreach (var group in new[] { "Must", "Strong" })
            wizard.Toggle(group);
        yield return ("3-choose-rest", wizard);
        _ = wizard.NextAsync();
        yield return ("4-copies", wizard);
        _ = wizard.NextAsync();
        Wait(() => wizard.CanHello);
        wizard.UseHello = true;
        _ = wizard.NextAsync("1234", "1234");
        yield return ("5-pin", wizard);
        _ = wizard.NextAsync("4826", "4826");
        Wait(() => wizard.Step == WizardStep.Key);
        yield return ("6-key", wizard);
        _ = wizard.NextAsync();
        _ = wizard.NextAsync("");
        yield return ("6-check", wizard);
        _ = wizard.NextAsync("key");
        Wait(() => wizard.HasStamp);
        Wait(() => wizard.HelloText == Loc.T("Wiz_HelloOn"));
        yield return ("7-on", wizard);

        var ids = list.Programs.Where(p => p.CanChoose && !p.Copy).Select(p => p.Id).ToArray();
        (wizard, search) = New(ids[^1]);
        ToCheck(wizard, search);
        _ = wizard.NextAsync("key");
        Wait(() => wizard.IsAsking);
        yield return ("7-ask", wizard);
        var restart = wizard.RestartAsync();
        yield return ("7-restart", wizard);
        Wait(() => restart.IsCompleted);
        yield return ("7-stuck", wizard);
        wizard.SelfClose();
        yield return ("7-self", wizard);
        wizard.Later();
        yield return ("7-later", wizard);

        list = list with { Programs = [], Others = [] };
        (wizard, search) = New();
        search.SetResult(new([], []));
        for (var step = WizardStep.Hello; step < WizardStep.Copies;)
        {
            _ = wizard.NextAsync();
            Wait(() => wizard.Step != step && wizard.Step != WizardStep.Search);
            step = wizard.Step;
        }

        yield return ("4-none", wizard);
        ToCheck(wizard, search);
        _ = wizard.NextAsync("key");
        Wait(() => wizard.Step == WizardStep.Guard);
        yield return ("7-none", wizard);
    }

    private sealed class Face : PawsOff.App.Backend.IHelloClient
    {
        public Task<bool> CanHelloAsync() => Task.FromResult(true);
        public Task<PinResult> TurnHelloOnAsync(string pin) => Task.FromResult(new PinResult(PinOutcome.Ok));
    }

    private sealed class Stubborn : PawsOff.App.Backend.IProgramRestart
    {
        public bool Knows(ProgramCard card) => true;

        public async Task<Action?> QuitAsync(ProgramCard card)
        {
            await Task.Delay(100);
            return null;
        }
    }

    // Время на штампе в снимках должно быть одно и то же.
    private sealed class Still : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Samples.Start;
    }

    /// <summary>Все вкладки в разных размерах с нарочно длинными именами: ничего не должно вылезать и молча обрезаться.</summary>
    private static void StretchWindow(DemoGuard guard, DenialEvent entry)
    {
        var word = new string('Ш', 80);
        var phrase = "SMX Panel Configuration and Update Utility for Professional Broadcasting Workstations 2027";
        ProtectedProgramState[] programs =
        [
            new("a", word, ProgramKind.Other, ProtectionStatus.Protected, @"D:\" + word + @"\" + word, word, null),
            new("b", phrase, ProgramKind.Game, ProtectionStatus.Error, @"C:\" + phrase, phrase, null),
            .. guard.Programs,
        ];
        var problems = new List<string>();
        foreach (var language in new[] { "en", "ru" })
        {
            Loc.Use(language);
            var model = new MainViewModel(true, new AppSettings(), _ => { }, _ => { });
            model.Reset(programs, guard.Settings);
            foreach (var id in new[] { "a", "b", "telegram" })
                model.Update(entry with { Id = Guid.NewGuid(), ProgramIds = [id] });
            model.Selected = model.Journal[0];
            ProgramCard Card(string id, string name, ProtectionLevel level, bool ready, ProgramChoice choice) => new(id, name, ProgramKind.Other, level, ready, false,
                name, null, [@"C:\" + word + @"\" + phrase], null, choice, null);
            model.SetPrograms(new([Card("a", word, ProtectionLevel.Must, true, ProgramChoice.Guard), Card("c", phrase, ProtectionLevel.Must, true, ProgramChoice.Undecided),
                Card("d", word + "2", ProtectionLevel.Strong, false, ProgramChoice.Undecided), Card("e", phrase, ProtectionLevel.Strong, true, ProgramChoice.Skip)],
                [new(word, phrase, false, @"C:\" + word)], programs));
            model.Catalog.Mark("a");
            var window = new MainWindow(model);
            var tabs = (System.Windows.Controls.TabControl)window.FindName("Tabs");
            foreach (var (width, height) in new[] { (window.MinWidth, window.MinHeight), (960, 640), (1920, window.MinHeight), (window.MinWidth, 1300), (2560, 1400) })
            {
                (window.Width, window.Height) = (width, height);
                for (var i = 0; i < tabs.Items.Count; i++)
                {
                    tabs.SelectedIndex = i;
                    var name = $"size-{language}{i}-{width}x{height}";
                    Render(window, name);
                    problems.AddRange(Cut((FrameworkElement)window.Content).Select(text => $"{name}: {text}"));
                }
            }
        }

        Loc.Use("ru");
        Assert.True(problems.Count == 0, string.Join('\n', problems.Distinct()));
    }

    /// <summary>Тексты, которые обрезаны без многоточия или торчат за край окна. Прокрутка не считается.</summary>
    private static IEnumerable<string> Cut(FrameworkElement root)
    {
        var queue = new Stack<(DependencyObject Node, bool Scrolls, Rect Bounds)>([(root, false, new(-1, -1, root.ActualWidth + 2, root.ActualHeight + 2))]);
        while (queue.TryPop(out var next))
        {
            var (node, scrolls, bounds) = next;
            if (node is UIElement { Visibility: not Visibility.Visible })
                continue;
            // Панель, которая режет содержимое по своему краю, прячет лишнее молча.
            if (!scrolls && node is FrameworkElement { ClipToBounds: true } panel)
                bounds.Intersect(Rect.Inflate(panel.TransformToAncestor(root).TransformBounds(new Rect(panel.RenderSize)), 1, 1));
            // Одна буква это заглушка вместо значка.
            if (node is System.Windows.Controls.TextBlock { Text.Length: > 1 } text)
            {
                var place = text.TransformToAncestor(root).TransformBounds(new Rect(text.RenderSize));
                if (text.TextTrimming == TextTrimming.None && System.Windows.Controls.Primitives.LayoutInformation.GetLayoutClip(text) is not null)
                    yield return $"обрезан «{Short(text.Text)}»";
                else if (!bounds.Contains(place) && (!scrolls || place.Right > bounds.Right))
                    yield return $"за краем «{Short(text.Text)}» {place}";
                else if (place.Width < 12)
                    yield return $"сжат «{Short(text.Text)}»";
            }

            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                queue.Push((VisualTreeHelper.GetChild(node, i), scrolls || node is System.Windows.Controls.ScrollViewer, bounds));
        }

        static string Short(string text) => text.Length > 40 ? text[..40] + "…" : text;
    }

    private static ResourceDictionary Dictionary(string name) =>
        new() { Source = new Uri($"/PawsOff.App;component/{name}.xaml", UriKind.Relative) };

    private static void Press(PinWindow window) => ((System.Windows.Controls.Button)window.FindName("Ok"))
        .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    private sealed class Background : PawsOff.App.Backend.IProgramRestart
    {
        public bool Knows(ProgramCard card) => true;
        public bool IsHidden(ProgramCard card) => true;
        public Task<Action?> QuitAsync(ProgramCard card) => Task.FromResult<Action?>(null);
    }

    private sealed class PinClient : PawsOff.App.Backend.IGuardClient
    {
        public event Action<bool>? ConnectionChanged { add { } remove { } }
        public event Action<IReadOnlyList<ProtectedProgramState>, GuardSettings>? SnapshotStarted { add { } remove { } }
        public event Action<DenialEvent>? EventChanged { add { } remove { } }
        public event Action<ProtectedProgramState>? ProgramChanged { add { } remove { } }
        public event Action<AccessState>? AccessChanged { add { } remove { } }
        public event Action<SelfEvent>? SelfChanged { add { } remove { } }
        public event Action<DecoyInfo>? DecoysChanged { add { } remove { } }
        public Task<GuardActionResult> PlaceDecoysAsync() => Task.FromResult(GuardActionResult.Ok);
        public Task<PinResult> RemoveDecoysAsync(string pin) => Task.FromResult(new PinResult(PinOutcome.Ok));
        public event Action<ProgramList>? ProgramsFound { add { } remove { } }
        public PawsOff.App.Backend.ISafeClient Safe { get; } = new SafeClient();
        public void Start() { }
        public void FindPrograms() { }
        public Task<GuardActionResult> GuardProgramAsync(string id) => Task.FromResult(GuardActionResult.Ok);
        public Task<GuardActionResult> KeepMoveAsync(string id) => Task.FromResult(GuardActionResult.Ok);
        public Task<GuardActionResult> AddPlacesAsync(IReadOnlyList<string> paths) => Task.FromResult(GuardActionResult.Ok);
        public Task<PinResult> SkipProgramsAsync(IReadOnlyList<string> ids, string pin) => Task.FromResult(new PinResult(PinOutcome.Ok));
        public Task<PinResult> ClearDataAsync(string id, string pin) => Task.FromResult(new PinResult(PinOutcome.Ok));
        public Task<PinResult> TrustPluginsAsync(string id, IReadOnlyList<string> hashes, string pin) => Task.FromResult(new PinResult(PinOutcome.Ok));
        public void Dispose() { }
        public Task<GuardActionResult> DecideAsync(Guid eventId, UserDecision decision) => Task.FromResult(GuardActionResult.Ok);
        public Task<PinResult> SetPinAsync(string? oldPin, string newPin) => Task.FromResult(new PinResult(PinOutcome.Ok));
        public Task<PinResult> PauseGuardAsync(string pin) => Task.FromResult(new PinResult(PinOutcome.Locked, 0, 900));
        public Task<PinResult> NewRecoveryKeyAsync(string pin) => Task.FromResult(new PinResult(PinOutcome.Ok, RecoveryKey: "7K2M-9XQ4-C0TW-H8VN-3JRA-E5ZD-1BGS"));
        public Task<PinResult> ConfirmRecoveryKeyAsync(string key) => Task.FromResult(new PinResult(PinOutcome.Ok));
    }

    private static bool IsPainted(FrameworkElement content, FrameworkElement below)
    {
        var bitmap = new RenderTargetBitmap((int)content.ActualWidth, (int)content.ActualHeight + 200, 96, 96, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
            context.DrawRectangle(new VisualBrush(content) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, new Rect(VisualTreeHelper.GetDescendantBounds(content).Size));
        bitmap.Render(visual);
        // Рисунок начинается там, где начинается видимое, а не там, где раскладка.
        var top = (int)Math.Ceiling(below.TranslatePoint(new Point(0, below.ActualHeight), content).Y - VisualTreeHelper.GetDescendantBounds(content).Top) + 2;
        var width = bitmap.PixelWidth * 4;
        var pixels = new byte[width * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, width, 0);
        return pixels.Skip(top * width).Any(b => b != 0);
    }

    // Окно установщика: все страницы, обе темы и английский, где строки длиннее.
    /// <param name="needsPin">null: страж не отвечает.</param>
    private sealed class FakeUpdate(bool? needsPin, IReadOnlyList<PawsOff.Core.OpenProgram> open, bool safe = false) : IProgramUpdate
    {
        public Version? From { get; init; } = new(0, 1, 0);
        public Version To => new(0, 2, 0);
        public int? Mark => 7;
        public bool IsGuarding { get; init; } = true;
        public IReadOnlyList<string> Restarted => [.. open.Select(p => p.Name)];
        public Task<PawsOff.Ipc.UpdateInfo?> LookAsync() => Task.FromResult(needsPin is { } pin ? new PawsOff.Ipc.UpdateInfo(1, pin, open, safe) : null);
        public Task<PinResult> AllowAsync(string pin) => throw new InvalidOperationException();
        public string? Key { get; private set; }
        public Task<PawsOff.Setup.KeyOutcome> UnlockAsync(string key)
        {
            Key = key;
            return Task.FromResult(PawsOff.Setup.KeyOutcome.Wrong);
        }

        public PawsOff.Setup.SetupResult Run(IReadOnlyList<PawsOff.Core.OpenProgram> programs, Action<PawsOff.Setup.SetupPart, double> progress, CancellationToken stop) => throw new InvalidOperationException();
    }

    private sealed class FakeRemoval(PawsOff.Ipc.RemovalInfo? info, PawsOff.App.Backend.DriverFate fate) : IProgramRemoval
    {
        public PawsOff.Ipc.RemovalInfo? Info { get; set; } = info;
        public int? Mark => 7;
        public bool IsGuarding { get; init; }
        public bool HasDriver => false;
        public IReadOnlyList<RecoveryProblem> Problems { get; init; } = [];
        public IReadOnlyList<string> Left { get; init; } = [];
        public IReadOnlyList<string> Restarted => [.. Info?.Open.Select(p => p.Name) ?? []];
        public bool Asked { get; private set; }
        public Task<PawsOff.Ipc.RemovalInfo?> LookAsync() => Task.FromResult(Info);
        public Task<PinResult> AllowAsync(string pin) => throw new InvalidOperationException();
        public Task<PawsOff.App.Backend.DriverFate> DriverAsync() => Task.FromResult(fate);
        public bool LeaveSafe() => Asked = true;
        public PawsOff.Setup.SetupResult Run(IReadOnlyList<PawsOff.Core.OpenProgram> open, PawsOff.Setup.RemovalWish wish, Action<PawsOff.Setup.SetupPart, double> progress, CancellationToken stop) => throw new InvalidOperationException();
    }

    private static void Removal(string tail)
    {
        static T Find<T>(SetupWindow window, string name) => (T)window.FindName(name);
        static void Click(SetupWindow window, string name) => Find<System.Windows.Controls.Button>(window, name).RaiseEvent(new(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        SetupWindow Open(FakeRemoval removal)
        {
            var window = new SetupWindow(removal, still: true);
            window.LookToRemoveAsync().GetAwaiter().GetResult();
            return window;
        }

        var edge = new PawsOff.Core.OpenProgram("edge", "Microsoft Edge", ProgramKind.Browser, [-1]);
        PawsOff.Core.OpenProgram[] many = [new("tg", "Telegram", ProgramKind.Telegram, [-1]), edge, new("obs", "OBS Studio", ProgramKind.Streaming, [-1]), new("steam", "Steam", ProgramKind.Game, [-1])];
        const string place = @"D:\Файлы сейфа Pawsoff";
        var stay = new FakeRemoval(new(1, true, [edge], false, place), new(true, null));
        var window = Open(stay);
        Assert.False(Find<System.Windows.Controls.Button>(window, "Ok").IsEnabled);
        Find<System.Windows.Controls.RadioButton>(window, "SafeKeep").IsChecked = true;
        Assert.True(Find<System.Windows.Controls.Button>(window, "Ok").IsEnabled);
        Render(window, "remove-safe" + tail);
        Click(window, "Ok");
        Assert.False(Find<System.Windows.Controls.Button>(window, "Ok").IsEnabled);
        Find<System.Windows.Controls.PasswordBox>(window, "Pin").Password = "4071";
        Assert.True(Find<System.Windows.Controls.Button>(window, "Ok").IsEnabled);
        Render(window, "remove-ask" + tail);
        window.Over(new(PawsOff.Setup.SetupEnd.Done, PawsOff.Setup.SetupPart.Open));
        Render(window, "remove-done-kept" + tail);

        // Расшифровать: ждём, пока сейфа не станет, и сами идём дальше.
        var back = new FakeRemoval(new(1, true, many, true, place), new(false, "Cryptomator"));
        window = Open(back);
        Find<System.Windows.Controls.RadioButton>(window, "SafeBack").IsChecked = true;
        Click(window, "Ok");
        Assert.True(back.Asked);
        window.LookToRemoveAsync().GetAwaiter().GetResult();
        Assert.Equal(Loc.T("Remove_WaitTitle"), Find<System.Windows.Controls.TextBlock>(window, "Heading").Text);
        Render(window, "remove-wait" + tail);
        back.Info = back.Info! with { SafeOpen = false, SafePlace = null };
        window.LookToRemoveAsync().GetAwaiter().GetResult();
        Assert.Equal(Loc.T("Remove_Ask"), Find<System.Windows.Controls.TextBlock>(window, "Heading").Text);
        Find<System.Windows.Controls.PasswordBox>(window, "Pin").Password = "4071";
        Assert.False(Find<System.Windows.Controls.Button>(window, "Ok").IsEnabled); // OBS
        Render(window, "remove-ask-many" + tail);

        window = Open(new(new(1, false, [], false, null), new(true, null)));
        Assert.True(Find<System.Windows.Controls.Button>(window, "Ok").IsEnabled);
        window.BeginRun();
        window.Pour.Report(PawsOff.Setup.SetupPart.Guard, 0);
        for (var i = 0; i < 120; i++)
            window.Advance(20);
        Render(window, "remove-run" + tail);

        window = Open(new(new(1, true, [], false, null), new(true, null)) { Problems = [new(RecoveryTrouble.Kept, @"C:\Users\demo\AppData\Roaming\Telegram Desktop\tdata", @"C:\ProgramData\PawsOff\vaults\telegram")] });
        window.Over(new(PawsOff.Setup.SetupEnd.Failed, PawsOff.Setup.SetupPart.CheckDriver, PawsOff.Setup.SetupProblem.FolderKept));
        Render(window, "remove-kept" + tail);
        window = Open(new(new(1, true, [], false, null), new(true, null)) { IsGuarding = true });
        window.Over(new(PawsOff.Setup.SetupEnd.Failed, PawsOff.Setup.SetupPart.Files, PawsOff.Setup.SetupProblem.ProgramOpen, "Telegram"));
        Render(window, "remove-failed" + tail);
        window = Open(new(new(1, true, [], false, null), new(true, null)) { Left = [@"C:\ProgramData\PawsOff\vaults\edge"], Problems = [new(RecoveryTrouble.Missing, @"C:\Users\demo\AppData\Roaming\obs-studio")] });
        window.Over(new(PawsOff.Setup.SetupEnd.Reboot, PawsOff.Setup.SetupPart.Open));
        Render(window, "remove-done-left" + tail);
        Render(Open(new(null, new(true, null))), "remove-stuck" + tail);
        PinMarkLine.Set(null);
    }

    private static void Setup(Application application)
    {
        SetupWindow Window(Version? driver = null, Version? newer = null) => new((_, _) => throw new InvalidOperationException(), 187L << 20, driver, newer, still: true);
        void Failed(string name, PawsOff.Setup.SetupResult result)
        {
            var window = Window();
            window.Over(result);
            Render(window, name);
        }

        foreach (var (theme, language) in new[] { ("Dark", "ru"), ("Light", "en") })
        {
            application.Resources.MergedDictionaries[0] = Dictionary("Look." + theme);
            Loc.Use(language);
            var tail = "-" + language;
            Removal(tail);
            Render(Window(), "setup-start" + tail);
            Render(Window(new(2, 3, 1), new(0, 3, 0)), "setup-newer" + tail);
            SetupWindow Checked(params PawsOff.Setup.SetupFault[] faults)
            {
                var window = new SetupWindow(() => faults, () => new FakeUpdate(true, []) { From = new(0, 2, 0) }, () => throw new InvalidOperationException(), 187L << 20, still: true);
                window.ShowChecked(faults);
                return window;
            }

            Render(Checked(), "setup-healthy" + tail);
            Render(Checked(new PawsOff.Setup.SetupFault(PawsOff.Setup.FaultKind.ServiceOff, "PawsOff"), new(PawsOff.Setup.FaultKind.ServiceOff, "PawsOff.Guard")), "setup-off" + tail);
            var damaged = Checked(new(PawsOff.Setup.FaultKind.FileMissing, @"Guard\PawsOff.Guard.exe"), new(PawsOff.Setup.FaultKind.FileMissing, @"Guard\coreclr.dll"),
                new(PawsOff.Setup.FaultKind.FileMissing, @"Guard\hostfxr.dll"), new(PawsOff.Setup.FaultKind.FileMissing, @"Guard\System.Private.CoreLib.dll"), new(PawsOff.Setup.FaultKind.FileChanged, "PawsOff.App.dll"),
                new(PawsOff.Setup.FaultKind.ServiceStopped, "PawsOff"), new(PawsOff.Setup.FaultKind.ServiceMissing, "PawsOff.Guard"), new(PawsOff.Setup.FaultKind.Driver, "WinFsp"));
            Render(damaged, "setup-damaged" + tail);
            ((System.Windows.Controls.Button)damaged.FindName("Ok")).RaiseEvent(new(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Assert.Equal(Loc.T("Update_Repair"), ((System.Windows.Controls.TextBlock)damaged.FindName("Heading")).Text);
            Render(damaged, "setup-repair" + tail);
            var run = Window();
            run.BeginRun();
            run.Pour.Report(PawsOff.Setup.SetupPart.Driver, 0);
            for (var i = 0; i < 150; i++)
                run.Advance(20);
            Render(run, "setup-run" + tail);
            Failed("setup-busy" + tail, new(PawsOff.Setup.SetupEnd.Failed, PawsOff.Setup.SetupPart.Driver, PawsOff.Setup.SetupProblem.Busy, "", 1618));
            Failed("setup-service" + tail, new(PawsOff.Setup.SetupEnd.Failed, PawsOff.Setup.SetupPart.Guard, PawsOff.Setup.SetupProblem.Service, "", 1053, Clean: false));
            Failed("setup-files" + tail, new(PawsOff.Setup.SetupEnd.Failed, PawsOff.Setup.SetupPart.Files, PawsOff.Setup.SetupProblem.NoSpace));
            Failed("setup-reboot" + tail, new(PawsOff.Setup.SetupEnd.Reboot, PawsOff.Setup.SetupPart.Open));

            SetupWindow Update(FakeUpdate update)
            {
                var window = new SetupWindow(update, 187L << 20, still: true);
                window.LookAsync().GetAwaiter().GetResult();
                return window;
            }

            PawsOff.Core.OpenProgram Open(string name, ProgramKind kind) => new(name, name, kind, [1]);
            var two = new[] { Open("Telegram", ProgramKind.Telegram), Open("Microsoft Edge", ProgramKind.Browser) };
            var ask = Update(new(true, two));
            Assert.False(((System.Windows.Controls.Button)ask.FindName("Ok")).IsEnabled);
            ((System.Windows.Controls.PasswordBox)ask.FindName("Pin")).Password = "4071";
            Assert.True(((System.Windows.Controls.Button)ask.FindName("Ok")).IsEnabled);
            Render(ask, "setup-update" + tail);
            Render(Update(new(true, [])), "setup-update-none" + tail);
            var live = Update(new(true, [.. two, Open("Discord", ProgramKind.Discord), Open("Steam", ProgramKind.Game), Open("OBS Studio", ProgramKind.Streaming)]));
            ((System.Windows.Controls.PasswordBox)live.FindName("Pin")).Password = "4071";
            Assert.False(((System.Windows.Controls.Button)live.FindName("Ok")).IsEnabled);
            Render(live, "setup-update-obs" + tail);
            var stuck = Update(new(null, []));
            var (fix, key) = ((System.Windows.Controls.Button)stuck.FindName("Ok"), (System.Windows.Controls.TextBox)stuck.FindName("KeyBox"));
            Assert.False(fix.IsEnabled);
            Render(stuck, "setup-update-stuck" + tail);
            key.Text = string.Concat(Enumerable.Repeat("AAAA-", 7));
            Assert.Equal(Loc.T("Update_KeyTypo"), ((System.Windows.Controls.TextBlock)stuck.FindName("Problem")).Text);
            Assert.False(fix.IsEnabled);
            key.Text = RecoveryKey.Create();
            Assert.True(fix.IsEnabled);
            stuck.ShowUnlocked(PawsOff.Setup.KeyOutcome.Wrong);
            Render(stuck, "setup-update-key" + tail);
            stuck.ShowUnlocked(PawsOff.Setup.KeyOutcome.Settings);
            Assert.Equal("", key.Text);
            Render(stuck, "setup-update-settings" + tail);
            Render(Update(new(true, [new("edge", "Microsoft Edge", PawsOff.Core.ProgramKind.Browser, [4]), new("tg", "Telegram", PawsOff.Core.ProgramKind.Telegram, [-1])], safe: true)), "setup-update-safe" + tail);
            var going = Update(new(true, two));
            going.BeginRun();
            going.Pour.Report(PawsOff.Setup.SetupPart.Driver, 0);
            for (var i = 0; i < 150; i++)
                going.Advance(20);
            Render(going, "setup-update-run" + tail);
            going.Over(new(PawsOff.Setup.SetupEnd.Done, PawsOff.Setup.SetupPart.Open));
            Render(going, "setup-updated" + tail);
            going.Over(new(PawsOff.Setup.SetupEnd.Failed, PawsOff.Setup.SetupPart.Guard, PawsOff.Setup.SetupProblem.Service, "", 1053));
            Render(going, "setup-update-failed" + tail);
            var broken = Update(new(true, two) { IsGuarding = false });
            broken.Over(new(PawsOff.Setup.SetupEnd.Failed, PawsOff.Setup.SetupPart.Driver, PawsOff.Setup.SetupProblem.FileInUse, Clean: false));
            Render(broken, "setup-update-broken" + tail);
            PinMarkLine.Set(null);
        }

        application.Resources.MergedDictionaries[0] = Dictionary("Look.Dark");
        Loc.Use("ru");
    }

    private static void Render(Window window, string name)
    {
        var content = (FrameworkElement)window.Content;
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        var size = new Size(window.Width, window.Height);
        if (double.IsNaN(size.Height))
        {
            // Высота по содержимому, как у настоящего окна.
            content.Measure(new Size(size.Width, window.MaxHeight));
            size.Height = Math.Ceiling(content.DesiredSize.Height);
        }

        content.Measure(size);
        content.Arrange(new Rect(size));
        content.UpdateLayout();

        if (Environment.GetEnvironmentVariable("PAWSOFF_RENDER") is not { Length: > 0 } folder)
            return;
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(window.Background, null, new Rect(size));
            // Без своей рамки кисть равняется по всему нарисованному, и лапа над карточкой сдвигала бы снимок.
            var box = new Rect((Point)VisualTreeHelper.GetOffset(content), content.RenderSize);
            context.DrawRectangle(new VisualBrush(content) { Stretch = Stretch.None, Viewbox = box, ViewboxUnits = BrushMappingMode.Absolute }, null,
                new Rect(content.Margin.Left, content.Margin.Top, content.ActualWidth, content.ActualHeight));
        }

        var bitmap = new RenderTargetBitmap((int)size.Width * 2, (int)size.Height * 2, 192, 192, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(folder, name + ".png"));
        encoder.Save(file);
    }

    private static void OnStaThread(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }
}

public class EventTextTests
{
    [Fact]
    public void Time_shows_milliseconds_of_first_and_last_attempt()
    {
        var text = new PawsOff.App.ViewModels.EventText(_ => null);
        var entry = Samples.Event() with
        {
            Time = Samples.Start.AddMilliseconds(12),
            LastTime = Samples.Start.AddMilliseconds(375),
        };
        Assert.Contains(text.Fields(entry), f => f.Value.EndsWith(":00:00.012 – "
            + entry.LastTime.ToLocalTime().ToString("HH:mm:ss.fff"), StringComparison.Ordinal));
        Assert.Contains(text.Fields(entry with { LastTime = entry.Time }), f => f.Value.EndsWith(":00:00.012", StringComparison.Ordinal));
    }
}

public class AlertRowsTests
{
    private static readonly PawsOff.App.ViewModels.EventText Text = new(_ => new ProtectedProgramState(
        "telegram", "Telegram", ProgramKind.Telegram, ProtectionStatus.Protected, @"C:\data\tdata", null, null));

    private static IEnumerable<Piece> Pieces(DenialEvent e) => Text.AlertRows(e).SelectMany(r => r.Lines).SelectMany(l => l.Pieces);

    [Fact]
    public void Marks_show_what_lit_the_fingers()
    {
        var entry = Samples.Event() with { Files = [@"C:\data\tdata\settingss", @"C:\data\tdata\key_datas"] };
        var marks = Pieces(entry).Where(p => p.Kind == PieceKind.Mark).Select(p => p.Text).ToArray();

        // Без подписи, только что появилась, из Загрузок, ключ входа. Скрипта в цепочке нет.
        Assert.Equal(4, TheftSignsReader.Count(TheftSignsReader.Read(entry)));
        Assert.Equal(4, marks.Length);
        Assert.Contains("Downloads", marks);
        Assert.Contains(@"tdata\key_datas", marks);
        Assert.Contains(Text.AlertRows(entry), r => r.ToString().Contains(@"tdata\key_datas, "));
    }

    [Fact]
    public void Hidden_characters_in_a_name_are_shown()
    {
        var entry = Samples.Event();
        entry = entry with { Process = entry.Process with { ImagePath = "C:\\x\\photo\u202Etxt.exe" } };
        Assert.DoesNotContain(Pieces(entry), p => p.Text.Contains('\u202E'));
        Assert.DoesNotContain('\u202E', PawsOff.App.ViewModels.EventText.TitleName(entry.Process.ImagePath));
    }

    [Fact]
    public void Long_name_keeps_its_extension()
    {
        var name = PawsOff.App.ViewModels.EventText.TitleName(@"C:\svchost_update_helper_x64.exe");
        Assert.Equal(21, name.Length);
        Assert.EndsWith(".exe", name);
    }
}

[Collection("Loc")]
public class JournalTextTests
{
    private static readonly PawsOff.App.ViewModels.EventText Text = new(_ => null);

    [Theory]
    [InlineData(@"C:\Users\demo\AppData\Roaming\Telegram Desktop\tdata", @"%AppData%\Telegram Desktop\tdata")]
    [InlineData(@"C:\Users\demo\AppData\Local\X", @"%LocalAppData%\X")]
    [InlineData(@"D:\users\demo\.ssh", @"%UserProfile%\.ssh")]
    [InlineData(@"C:\Program Files\Steam", @"C:\Program Files\Steam")]
    public void Folder_is_shown_without_the_user_name(string path, string expected) =>
        Assert.Equal(expected, PawsOff.App.ViewModels.EventText.ShortFolder(path));

    [Theory]
    [InlineData(@"C:\Users\demo\AppData\Local\X", @"%LocalAppData%\X")]
    [InlineData(@"c:\users\DEMO\AppData\Local\X", @"%LocalAppData%\X")]
    [InlineData(@"C:\Users\kate\AppData\Local\X", @"kate: %LocalAppData%\X")]
    [InlineData(@"C:\Users\demo2\.ssh", @"demo2: %UserProfile%\.ssh")]
    [InlineData(@"C:\Users\Public\X", @"C:\Users\Public\X")]
    [InlineData(@"D:\Games\Steam", @"D:\Games\Steam")]
    public void Folder_of_another_account_is_shown_with_its_name(string path, string expected) =>
        Assert.Equal(expected, PawsOff.App.ViewModels.EventText.ShortFolder(path, @"C:\Users\demo"));

    [Fact]
    public void Scale_appears_from_three_signs()
    {
        var thief = Samples.Event();
        var own = thief with { FirstSeen = thief.Time.AddYears(-1), Process = thief.Process with { ImagePath = @"C:\Tools\a.exe" } };

        Assert.True(Text.Row(thief).IsScale);
        Assert.False(Text.Row(own).IsScale);
    }

    [Fact]
    public void Process_from_before_the_restart_is_not_called_frozen()
    {
        var old = Samples.Event() with { Decision = UserDecision.KeepFrozen, Frozen = false, ProcessGone = true };
        Assert.Equal(Loc.T("Outcome_Denied"), PawsOff.App.ViewModels.EventText.ShortOutcome(old));
    }

    [Fact]
    public void State_next_to_the_name_follows_the_guard()
    {
        var model = new MainViewModel(false, new AppSettings(), _ => { }, _ => { });
        ProtectedProgramState Program(string id, ProtectionStatus status) => new(id, id, ProgramKind.Other, status, @"C:\" + id, "P", null);
        Assert.Equal("NoLink", model.State);
        model.SetConnected(true);
        Assert.Equal("Empty", model.State);
        model.Reset([Program("a", ProtectionStatus.Protected), Program("b", ProtectionStatus.Protected)], new GuardSettings());
        Assert.Equal("On", model.State);
        model.UpdateProgram(Program("b", ProtectionStatus.Error));
        Assert.Equal("Partial", model.State);
        model.UpdateProgram(Program("a", ProtectionStatus.Off));
        Assert.Equal("Off", model.State);
        model.SetConnected(false);
        Assert.Equal("NoLink", model.State);
    }

    [Fact]
    public void Update_keeps_the_selected_row_and_program()
    {
        var model = new MainViewModel(true, new AppSettings(), _ => { }, _ => { });
        ProtectedProgramState Program(string id) => new(id, id, ProgramKind.Other, ProtectionStatus.Protected, @"C:\" + id, "P", null);
        model.Reset([Program("a"), Program("b")], new GuardSettings());
        model.SelectedProgram = model.Programs[1];
        var entry = Samples.Event() with { ProgramIds = ["b"] };
        model.Update(entry);
        model.Selected = model.Journal[0];

        model.Update(entry with { Attempts = 7 });

        Assert.Equal(7, model.Selected!.Event.Attempts);
        Assert.Equal("b", model.SelectedProgram!.Id);
        Assert.NotEqual(Loc.T("Denials_None"), model.SelectedProgram.LastDenial);
    }
}
