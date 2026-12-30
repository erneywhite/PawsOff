using System.Security.Principal;
using System.Security.AccessControl;
using System.Runtime.InteropServices;
using PawsOff.Core;
using PawsOff.Protection;

namespace PawsOff.Tests;

// Том WinFsp, заморозка и карантин проверяются в виртуальной машине: tests/PawsOff.VmProbe.
public sealed class ProtectionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("pawsoff-").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private static VaultConfig Vault(string id = "telegram") => new()
    {
        Id = id, Name = "Telegram", RealPath = @"C:\data\t", ViewPath = @"C:\u\tdata", Exe = @"C:\u\Telegram.exe",
        Publisher = "Telegram FZ-LLC", UserSid = "S-1-5-21-1",
    };

    private GuardConfig RoundTrip(params VaultConfig[] vaults)
    {
        var path = Path.Combine(_dir, "guard.json");
        new GuardConfig { Vaults = vaults }.Save(path);
        return GuardConfig.Load(path);
    }

    [Fact]
    public void Config_survives_save()
    {
        var vault = Vault() with { Masks = [@"C:\u\app-*\Telegram.exe"] };
        Assert.Equivalent(vault, Assert.Single(RoundTrip(vault).Vaults), strict: true);
        // Маска без издателя пустила бы кого угодно.
        Assert.Throws<InvalidDataException>(() => RoundTrip(vault with { Publisher = null, AllowUnsigned = true }));
    }

    [Fact]
    public void Config_rejects_dangerous_values()
    {
        Assert.Throws<InvalidDataException>(() => RoundTrip(Vault(@"..\x")));
        Assert.Throws<InvalidDataException>(() => RoundTrip(Vault() with { Publisher = null }));
        Assert.Throws<InvalidDataException>(() => RoundTrip(Vault() with { Exe = "Telegram.exe" }));
        Assert.Throws<InvalidDataException>(() => RoundTrip(Vault(), Vault("TELEGRAM")));
        Assert.Single(RoundTrip(Vault() with { Publisher = null, AllowUnsigned = true }).Vaults);
    }

    [Fact]
    public void Config_ruined_by_a_power_cut_comes_from_its_copy()
    {
        var path = Path.Combine(_dir, "guard.json");
        new GuardConfig { Vaults = [Vault()] }.Save(path);
        File.WriteAllBytes(path, []);
        Assert.Single(GuardConfig.Load(path).Vaults);
        File.WriteAllBytes(path, new byte[300]);
        Assert.Single(GuardConfig.Load(path).Vaults);
        File.Delete(path);
        Assert.Single(GuardConfig.Load(path).Vaults);
        File.WriteAllText(path + ".bak", "{");
        Assert.ThrowsAny<Exception>(() => GuardConfig.Load(path));
    }

    [Fact]
    public void Rules_come_from_the_catalog_every_time()
    {
        var catalog = PawsOff.Core.Catalog.ProgramCatalog.Load();
        Assert.Equal("--secrets file", Vault("discord-phoenix").WithRules(catalog).Require);
        Assert.Equal("--secrets file", Vault("discord-phoenix-5a770a88").WithRules(catalog).Require);
        Assert.Null(Vault("discord").WithRules(catalog).Require);
        Assert.DoesNotContain("%", Assert.Single(Vault("obs").WithRules(catalog).Plugins));
        Assert.Null(Vault("probe").WithRules(catalog).Require);
    }

    [Fact]
    public void Reinstalled_browser_is_recognized_in_its_other_folder()
    {
        var catalog = PawsOff.Core.Catalog.ProgramCatalog.Load();
        using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
        VaultConfig Mine(string id) => (Vault(id) with { UserSid = me.User!.Value, Kind = ProgramKind.Browser, Publisher = "x" }).WithRules(catalog).WithRules(catalog);
        var other = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) + @"\Vivaldi\Application\vivaldi.exe";

        Assert.Single(Mine("vivaldi").Masks, other);
        Assert.True(Mine("vivaldi").IsQuiet(Path.Combine(Path.GetDirectoryName(other)!, "update_notifier.exe"), "x"));
        Assert.DoesNotContain(other, Mine("vivaldi-5a770a88").Masks);
        // У OBS плагины проверяются только вместе с её собственным exe.
        Assert.Empty(Mine("obs").Masks);

        var here = Path.Combine(_dir, "vivaldi.exe");
        File.WriteAllText(here, "");
        Assert.True((Vault("a") with { Kind = ProgramKind.Browser, Exe = here }).IsLoose());
        Assert.False((Vault("a") with { Kind = ProgramKind.Messenger, Exe = here }).IsLoose());
        // Место в профиле само не появляется, а записанное прошлой версией уходит.
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Assert.All(Mine("firefox").Masks, m => Assert.False(m.StartsWith(local, StringComparison.OrdinalIgnoreCase), m));
        var old = Vault("firefox") with { UserSid = me.User!.Value, Kind = ProgramKind.Browser, Publisher = "x", Masks = [local + @"\Mozilla Firefox\firefox.exe"] };
        Assert.DoesNotContain(old.Masks[0], old.WithRules(catalog).Masks);

        // Прежний файл исчез, а в Program Files есть новый: старое место больше не действует.
        var installed = Directory.EnumerateFiles(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) + @"\dotnet", "dotnet.exe").First();
        var moved = Vault("a") with { Kind = ProgramKind.Browser, Exe = here, Masks = [installed, @"C:\u\*\a.exe"] };
        Assert.Equal(here, moved.WithoutOldPlace().Exe);
        File.Delete(here);
        Assert.Equal(installed, moved.WithoutOldPlace().Exe);
        Assert.Equal([installed], moved.WithoutOldPlace().Masks);
    }

    [Theory]
    [InlineData("a.exe --secrets file", true)]
    [InlineData("\"C:\\x y\\a.exe\" --no-tray --secrets=file", true)]
    [InlineData("a.exe --secrets file --url -- discord://x", true)]
    [InlineData("a.exe", false)]
    [InlineData("a.exe --secrets keychain", false)]
    [InlineData("a.exe --url -- \"--secrets file\"", false)]
    [InlineData("a.exe -- --secrets file", false)]
    [InlineData("a.exe \"--secrets file\"", false)]
    [InlineData("a.exe --secrets file --secrets keychain", false)]
    [InlineData(null, false)]
    public void Launch_rule_reads_real_arguments(string? line, bool holds) => Assert.Equal(holds, LaunchRule.Holds(line, "--secrets file"));

    [Fact]
    public void Broken_config_is_an_error()
    {
        var path = Path.Combine(_dir, "guard.json");
        File.WriteAllText(path, "{");
        Assert.ThrowsAny<Exception>(() => GuardConfig.Load(path));
    }

    [Fact]
    public void First_seen_is_remembered_until_the_file_changes()
    {
        var store = Path.Combine(_dir, "seen.txt");
        var exe = Path.Combine(_dir, "a.exe");
        File.WriteAllText(exe, "1");
        var first = new FirstSeen(store).Note(exe);
        Assert.Equal(first, new FirstSeen(store).Note(exe));
        File.WriteAllText(exe, "22");
        Assert.True(new FirstSeen(store).Note(exe) > first);
    }

    [Fact]
    public void Old_file_is_not_new_at_the_first_denial()
    {
        var exe = Path.Combine(_dir, "old.exe");
        File.WriteAllText(exe, "1");
        var year = DateTime.UtcNow.AddYears(-1);
        File.SetCreationTimeUtc(exe, year);
        File.SetLastWriteTimeUtc(exe, year);
        Assert.Equal(year, new FirstSeen(Path.Combine(_dir, "seen2.txt")).Note(exe).UtcDateTime);
    }

    [Fact]
    public void Link_leads_to_target_and_cannot_be_removed_while_held()
    {
        var (target, link) = (Path.Combine(_dir, "target"), Path.Combine(_dir, "link"));
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "x"), "1");
        SystemFolders.CreateLink(link, target);
        Assert.Equal(target, SystemFolders.LinkTarget(link));
        Assert.Null(SystemFolders.LinkTarget(target));
        Assert.True(File.Exists(Path.Combine(link, "x")));
        using (SystemFolders.HoldLink(link))
        {
            Assert.ThrowsAny<IOException>(() => Directory.Move(link, link + "2"));
            Assert.ThrowsAny<IOException>(() => Directory.Delete(link));
        }

        Directory.Delete(link);
        Assert.True(File.Exists(Path.Combine(target, "x")));
    }

    [Theory]
    [InlineData("O:SYG:SYD:P(A;;FA;;;SY)(A;;0x1200a9;;;S-1-5-21-1-2-3-1001)", true)]
    [InlineData("O:S-1-5-21-1-2-3-1001G:SYD:P(A;;FA;;;SY)(A;;0x1200a9;;;S-1-5-21-1-2-3-1001)", false)]
    [InlineData("O:SYG:SYD:(A;;FA;;;SY)(A;;0x1200a9;;;S-1-5-21-1-2-3-1001)", false)]
    [InlineData("O:SYG:SYD:AI(A;OICIID;FA;;;SY)(A;OICIID;FA;;;S-1-5-21-1-2-3-1001)", false)]
    [InlineData("O:SYG:SYD:P(A;;FA;;;SY)(A;;FA;;;S-1-5-21-1-2-3-1001)", false)]
    [InlineData("O:SYG:SYD:P(A;;FA;;;SY)(A;;0x1200a9;;;S-1-5-21-1-2-3-1002)", false)]
    [InlineData("O:SYG:SY", false)]
    public void Link_the_user_can_redirect_is_not_ours(string rights, bool ours) =>
        Assert.Equal(ours, SystemFolders.HasOwnLinkRights(new System.Security.AccessControl.RawSecurityDescriptor(rights), "S-1-5-21-1-2-3-1001"));

    [Fact]
    public void Folder_made_by_ordinary_user_is_not_trusted()
    {
        if (Environment.IsPrivilegedProcess)
            return; // папку создал бы администратор, а ему верим
        Assert.Throws<UnauthorizedAccessException>(() => SystemFolders.EnsurePrivate(_dir));
    }

    [Fact]
    public void Publisher_is_found_in_catalog_and_missing_for_unsigned()
    {
        Assert.StartsWith("Microsoft", Signatures.Publisher(Path.Combine(Environment.SystemDirectory, "cmd.exe")));
        var copy = Path.Combine(_dir, "x.exe");
        File.WriteAllText(copy, "not signed");
        Assert.Null(Signatures.Publisher(copy));
    }

    [Fact]
    public void Identity_accepts_own_process_and_rejects_other_path()
    {
        var self = Environment.ProcessPath!;
        var other = new ProgramIdentity(@"C:\nope.exe", null);
        Assert.Equal(DenialReason.OtherProgram, other.Check(Environment.ProcessId)!.Reason);

        var identity = new ProgramIdentity(self, null);
        Assert.Equal(DenialReason.StartedBeforeGuard, identity.Check(Environment.ProcessId)!.Reason);
        identity.GuardedFrom(DateTimeOffset.Now.AddDays(-30));
        Assert.NotEqual(DenialReason.StartedBeforeGuard, identity.Check(Environment.ProcessId)?.Reason);

        var signed = new ProgramIdentity(self, "Nobody");
        Assert.Equal(DenialReason.BadSignature, signed.Check(Environment.ProcessId)!.Reason);
    }

    [Fact]
    public void Process_older_than_the_volume_survives_until_it_exits()
    {
        var known = Path.Combine(_dir, "known.txt");
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c pause") { RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true })!;
        var key = process.Id + ":" + process.StartTime.ToFileTime();
        File.WriteAllLines(known, ["мусор", "5", process.Id + ":1", key]);
        var identity = new ProgramIdentity(@"C:\nope.exe", null, known);
        identity.GuardedFrom(DateTimeOffset.Now.AddDays(-30));
        Assert.Empty(identity.Survivors());
        identity.GuardedFrom(DateTimeOffset.Now.AddMinutes(1));
        Assert.Equal([key], identity.Survivors());
        // Описатель держим мы сами: такой процесс всё равно уже вышел.
        process.Kill();
        process.WaitForExit();
        Assert.Empty(identity.Survivors());
    }

    [Fact]
    public void Ancestry_and_connections_do_not_fail()
    {
        var parents = new List<ProcessInfo>();
        Processes.Ancestry(Environment.ProcessId, parents.Add);
        Assert.NotEmpty(parents);
        Assert.All(parents, p => Assert.NotEmpty(p.ImagePath));
        Assert.NotNull(Processes.Connections(Environment.ProcessId));
    }

    [Fact]
    public void Data_goes_home_by_its_link_when_settings_are_lost()
    {
        string At(string name) => Path.Combine(_dir, name);
        var (store, mounts) = (At("vaults"), At("mounts"));
        foreach (var id in new[] { "edge", "fork", "twin", "twin-2", "told", "empty" })
            Directory.CreateDirectory(Path.Combine(store, id));
        foreach (var id in new[] { "edge", "fork", "twin", "twin-2", "told" })
            File.WriteAllText(Path.Combine(store, id, "login"), id);
        foreach (var id in new[] { "edge", "twin" })
            SystemFolders.CreateLink(At(id), Path.Combine(mounts, id));
        SystemFolders.CreateLink(At("other"), At("elsewhere"));

        RecoveryProblem[] told = [new(RecoveryTrouble.Kept, At("told"), Path.Combine(store, "told"))];
        var left = LostVaults.Return([store, At("no disk")], mounts, () => [At("other"), At("edge"), At("twin")], told);

        Assert.Equal("edge", File.ReadAllText(Path.Combine(At("edge"), "login")));
        Assert.Null(SystemFolders.LinkTarget(At("edge")));
        Assert.False(Directory.Exists(Path.Combine(store, "edge")));
        // Чьи остальные, не понять: лежат, где лежали.
        Assert.Equal(["fork", "twin", "twin-2"], left.Select(p => Path.GetFileName(p.Subject)).Order());
        Assert.All(left, p => Assert.True(p is { Kind: RecoveryTrouble.Unplaced, Again: false } && File.Exists(Path.Combine(p.Subject, "login"))));
        // Ссылки в никуда общая уборка не удалит.
        Directory.Delete(At("other"));
        Directory.Delete(At("twin"));
    }

    // Ссылка со значком помечена «только чтение», такую Windows сама удалять не даёт.
    [Fact]
    public void RestoreRemovesMarkedLinkAndLeavesPlainFolder()
    {
        var (real, view) = (Path.Combine(_dir, "real"), Path.Combine(_dir, "view"));
        Directory.CreateDirectory(real);
        File.WriteAllText(Path.Combine(real, "x"), "1");
        SystemFolders.CreateLink(view, Path.Combine(_dir, "mount"));
        SystemFolders.MarkLink(view, custom: true);
        Assert.True(File.GetAttributes(view).HasFlag(FileAttributes.ReadOnly | FileAttributes.ReparsePoint));
        Assert.Null(VaultRestore.Run(real, view, Path.Combine(_dir, "mount")));
        Assert.Equal("1", File.ReadAllText(Path.Combine(view, "x")));
        Assert.False(File.GetAttributes(view).HasFlag(FileAttributes.ReadOnly));
        Assert.False(File.Exists(Path.Combine(view, "desktop.ini")));
    }

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetFileSecurity(string path, uint what, byte[] descriptor);

    /// <summary>У Claude расширения живут в процессах Node, а куки читает сетевой: он тоже внутренний, но пускать его надо.</summary>
    [Theory]
    [InlineData("a.exe --type=utility --utility-sub-type=node.mojom.NodeService --lang=en", "utility-sub-type=node.mojom.NodeService", true)]
    [InlineData("a.exe --type=utility --utility-sub-type=network.mojom.NetworkService", "utility-sub-type=node.mojom.NodeService", false)]
    [InlineData("a.exe --type=utility", "type", true)]
    [InlineData("a.exe", "utility-sub-type=node.mojom.NodeService", false)]
    [InlineData(null, "utility-sub-type=node.mojom.NodeService", true)]
    public void Inner_process_may_be_told_by_its_kind(string? line, string inner, bool found) => Assert.Equal(found, LaunchRule.IsInner(line, inner));

    [Theory]
    [InlineData("chrome.exe --remote-debugging-port=9222", "remote-debugging-port")]
    [InlineData("chrome.exe /Remote-Debugging-Port 9222", "Remote-Debugging-Port")]
    [InlineData("firefox.exe -- -marionette", "marionette")]
    [InlineData("firefox.exe -osint -url https://example.com/?marionette=1", null)]
    [InlineData("firefox.exe marionette", null)]
    [InlineData("firefox.exe -osint -url https://example.com/?next=/marionette&a=-marionette", null)]
    [InlineData("firefox.exe \"a\"\" -marionette=1 \"", "marionette")]
    [InlineData("firefox.exe -contentproc -greomni a.ja", null)]
    [InlineData("firefox.exe -contentproc -marionette", "marionette")]
    [InlineData("firefox.exe \"a\"\" -marionette \"", "marionette")]
    [InlineData("firefox.exe", null)]
    [InlineData(null, "?")]
    public void Browser_that_gives_its_data_away_is_recognized(string? line, string? found) =>
        Assert.Equal(found, LaunchRule.Forbidden(line, ["remote-debugging-port", "marionette", "greomni"]));

    [Theory]
    [InlineData(@"\Default\Network\Cookies", 0x120089u, true)]
    [InlineData(@"\Default\login data", 0x80000001u, true)]
    [InlineData(@"\Default\Network\Cookies", 0x12019Fu, false)]
    [InlineData(@"\Default\Network\Cookies", 0x120080u, false)]
    [InlineData(@"\Default\Network\Cookies-journal", 0x120089u, false)]
    [InlineData(@"\Local State", 0x120089u, false)]
    public void Browser_does_not_copy_its_own_databases(string file, uint access, bool copying) =>
        Assert.Equal(copying, new VaultConfig { Id = "", Name = "", Exe = "", RealPath = "", ViewPath = "", UserSid = "", Databases = ["Cookies", "Login Data"] }.IsCopying(file, access));

    [Theory]
    [InlineData("chrome.exe --type=utility --utility-sub-type=network.mojom.NetworkService --service-sandbox-type=network", true)]
    [InlineData("chrome.exe --type=utility --utility-sub-type=network.mojom.NetworkService --service-sandbox-type=none", false)]
    [InlineData("chrome.exe", false)]
    [InlineData(null, false)]
    public void Network_sandbox_is_noticed(string? line, bool found) => Assert.Equal(found, LaunchRule.HasNetworkSandbox(line));

    [Theory]
    [InlineData(@"C:\Users\u\AppData\Local\Vivaldi\a.dll", "Vivaldi Technologies AS", true)]
    [InlineData(@"C:\Users\u\AppData\Local\Vivaldi\a.dll", "Microsoft Corporation", true)]
    [InlineData(@"C:\Users\u\AppData\Local\Vivaldi\a.dll", "Some Company", false)]
    [InlineData(@"C:\Users\u\AppData\Local\Vivaldi\a.dll", null, false)]
    [InlineData(@"C:\Program Files\Antivirus\a.dll", "Some Company", true)]
    [InlineData(@"C:\ProgramData\obs-studio-hook\graphics-hook64.dll", "OBS Project, LLC", true)]
    public void Strange_signature_does_not_pass_next_to_a_browser(string path, string? publisher, bool trusted)
    {
        Assert.Equal(trusted, ModuleCheck.IsTrusted(path, publisher, "Vivaldi Technologies AS"));
        Assert.True(ModuleCheck.IsTrusted(path, publisher, null));
    }

    [Theory]
    [InlineData(@"\Default\Edge Profile.ico", 0x120089u, true)]
    [InlineData(@"\Profile 2\Google Profile.ico", 0x1u, true)]
    [InlineData(@"\Default\Edge Profile.ico", 0x0u, true)]
    [InlineData(@"\Default\Edge Profile.ico", 0x2u, false)]
    [InlineData(@"\Default\Edge Profile.ico", 0x10000u, false)]
    [InlineData(@"\Default\Edge Profile.ico", GuardedVolume.Creating, false)]
    [InlineData(@"\Default\Login Data", 0x1u, false)]
    [InlineData(@"\Default\Network\Edge Profile.ico", 0x1u, false)]
    [InlineData(@"\Default\Edge Profile.ico:x", 0x1u, false)]
    [InlineData(@"\Default", 0x1u, false)]
    public void Explorer_may_only_read_the_profile_picture(string file, uint access, bool allowed)
    {
        var config = new VaultConfig { Id = "", Name = "", Exe = "", RealPath = "", ViewPath = "", UserSid = "", Kind = ProgramKind.Browser };
        Assert.Equal(allowed, config.IsTaskbarIcon(file, access));
        Assert.False((config with { Kind = ProgramKind.Telegram }).IsTaskbarIcon(file, access));
    }

    [Fact]
    public void Owner_of_a_process_is_known()
    {
        using var handle = Processes.Open(Environment.ProcessId, Native.ProcessQueryLimited);
        using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
        Assert.Equal(me.User!.Value, Processes.UserOf(handle));
        Assert.NotEmpty(Processes.CommandLines(Environment.ProcessPath!, []));
    }

    [Fact]
    public void Environment_of_another_process_is_read_and_checked()
    {
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c pause") { RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true };
        start.Environment["SslKeyLogFile"] = @"C:\ключи.txt";
        start.Environment["XUL_APP_FILE"] = "";
        using var process = System.Diagnostics.Process.Start(start)!;
        // Подсказка на экране значит, что процесс уже работает.
        process.StandardOutput.Read();
        using var handle = Processes.Open(process.Id, Native.ProcessQuery | Native.ProcessVmRead);
        var block = Processes.Environment(handle)!;
        process.Kill();

        Assert.Contains(@"SslKeyLogFile=C:\ключи.txt", block);
        Assert.Equal("SslKeyLogFile", LaunchRule.ForbiddenVariable(block, ["XUL_APP_FILE", "SSLKEYLOGFILE"]));
        Assert.Null(LaunchRule.ForbiddenVariable(block, ["XUL_APP_FILE", "KEYLOGFILE", ""]));
        Assert.Null(LaunchRule.ForbiddenVariable([@"=C:=C:\x", "=", "", "A"], ["=C:X", "A", ""]));
        Assert.Equal("?", LaunchRule.ForbiddenVariable(null, ["A"]));
    }

    [Fact]
    public void InterruptedRestoreGivesRightsBackNextTime()
    {
        var (real, view) = (Path.Combine(_dir, "gone"), Path.Combine(_dir, "back"));
        var info = Directory.CreateDirectory(view);
        File.WriteAllText(Path.Combine(view, "x"), "1");
        var guests = new SecurityIdentifier(WellKnownSidType.BuiltinGuestsSid, null);
        bool Stale() => new FileInfo(Path.Combine(view, "x")).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().Any(r => r.IdentityReference == guests);
        // Права хранилища дошли до файлов.
        var locked = info.GetAccessControl();
        locked.SetAccessRuleProtection(true, true);
        locked.AddAccessRule(new(guests, FileSystemRights.Read, InheritanceFlags.ObjectInherit | InheritanceFlags.ContainerInherit, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(locked);
        Assert.True(Stale());
        // А обычные вернулись только самой папке: на этом нас и оборвали.
        var normal = new DirectoryInfo(_dir).GetAccessControl();
        Assert.True(SetFileSecurity(view, 0x20000004, normal.GetSecurityDescriptorBinaryForm()));
        Assert.True(Stale());

        Assert.Null(VaultRestore.Run(real, view, Path.Combine(_dir, "mount")));
        Assert.True(Stale());
        Assert.Null(VaultRestore.Run(real, view, Path.Combine(_dir, "mount"), wasTaken: true));
        Assert.False(Stale());
        Assert.Equal("1", File.ReadAllText(Path.Combine(view, "x")));
    }

    [Fact]
    public void RightsAreNotGivenBackThroughALink()
    {
        var (elsewhere, view) = (Path.Combine(_dir, "elsewhere"), Path.Combine(_dir, "swapped"));
        var info = Directory.CreateDirectory(elsewhere);
        var closed = info.GetAccessControl();
        closed.SetAccessRuleProtection(true, true);
        info.SetAccessControl(closed);
        SystemFolders.CreateLink(view, elsewhere);
        Assert.NotNull(VaultRestore.Run(Path.Combine(_dir, "gone"), view, Path.Combine(_dir, "mount"), wasTaken: true));
        Assert.True(info.GetAccessControl().AreAccessRulesProtected);
        // Обычная уборка ссылку не удаляет.
        SystemFolders.MarkLink(view, custom: false);
        Assert.True(Native.RemoveDirectory(view));
    }

    [Fact]
    public void Safe_shortcut_is_held_and_a_foreign_file_is_moved_aside()
    {
        var path = SafeShortcut.PathFor(Path.Combine(_dir, "Сейф"));
        var me = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
        void Log(string text) { }
        using (SafeShortcut.Place(path, [1, 2, 3], me, Log, me))
        {
            Assert.Equal([1, 2, 3], File.ReadAllBytes(path));
            Assert.ThrowsAny<Exception>(() => File.Delete(path));
            Assert.ThrowsAny<Exception>(() => File.Move(path, path + "2"));
            Assert.ThrowsAny<Exception>(() => File.WriteAllText(path, "x"));
        }

        // Тот же остаётся, устаревший переписываем.
        SafeShortcut.Place(path, [1, 2, 3], me, Log, me).Dispose();
        SafeShortcut.Place(path, [4], me, Log, me).Dispose();
        Assert.Equal([4], File.ReadAllBytes(path));
        Assert.Single(Directory.GetFiles(_dir, "Сейф.lnk*"));

        // Файл не системный: отодвигаем. Свой с владельцем SYSTEM из теста не создать.
        Assert.False(SafeShortcut.Remove(path));
        Assert.ThrowsAny<Exception>(() => SafeShortcut.Place(path, [5], me, Log).Dispose());
        Assert.Equal([4], File.ReadAllBytes(Assert.Single(Directory.GetFiles(_dir, "Сейф.lnk.foreign-*"))));
    }

    // Steam при обновлении переименовывает себя в steam.exe.old и только потом меняет остальные файлы.
    [Fact]
    public void Checked_program_stays_itself_when_its_file_is_renamed()
    {
        var exe = Path.Combine(_dir, "steam.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), exe);
        ProgramIdentity Identity()
        {
            var made = new ProgramIdentity(exe, null);
            made.GuardedFrom(DateTimeOffset.FromFileTime(0));
            return made;
        }

        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "-n 30 127.0.0.1") { CreateNoWindow = true, RedirectStandardOutput = true })!;
        try
        {
            var identity = Identity();
            // Моды вроде Windhawk вставляют свои dll во все процессы, и отказ из-за них здесь возможен. Проверяем только имя.
            Assert.NotEqual(DenialReason.OtherProgram, identity.Check(process.Id)?.Reason);
            File.Move(exe, exe + ".old");
            Assert.NotEqual(DenialReason.OtherProgram, identity.Check(process.Id)?.Reason);
            // Кто пришёл уже под чужим именем, своим не становится.
            Assert.Equal(DenialReason.OtherProgram, Identity().Check(process.Id)!.Reason);
        }
        finally
        {
            process.Kill();
            process.WaitForExit();
        }
    }

    [Fact]
    public void Code_of_a_program_is_read_by_all_and_changed_by_itself()
    {
        Assert.False(CodeVault.IsChange(0));
        Assert.False(CodeVault.IsChange(Native.ReadOnlyAccess));
        // Запись, дозапись, атрибуты, удаление, смена прав и владельца, создание.
        Assert.All(new uint[] { 0x2, 0x4, 0x10, 0x40, 0x100, 0x10000, 0x40000, 0x80000, GuardedVolume.Creating | 0x80 }, a => Assert.True(CodeVault.IsChange(a)));

        using var code = new CodeVault(@"D:\Steam", "steamui", @"package\tmp\steamui", @"D:\v", @"C:\m", (_, _, _) => false);
        Assert.Equal(@"D:\Steam\steamui\a.js", code.Shown(@"\main\a.js"));
        Assert.Equal(@"D:\Steam\package\tmp\steamui\a.js", code.Shown(@"\new\a.js"));
        Assert.Equal(@"D:\Steam\steamui", code.Shown(@"\"));
    }

    [Fact]
    public void Folder_is_not_created_through_a_planted_link()
    {
        var (real, outside) = (Path.Combine(_dir, "package"), Path.Combine(_dir, "outside"));
        SystemFolders.CreateFolder(Path.Combine(real, "tmp"));
        Assert.True(Directory.Exists(Path.Combine(real, "tmp")));

        Directory.CreateDirectory(outside);
        SystemFolders.CreateLink(Path.Combine(_dir, "planted"), outside);
        Assert.Throws<IOException>(() => SystemFolders.CreateFolder(Path.Combine(_dir, "planted", "tmp")));
        Assert.Empty(Directory.GetFileSystemEntries(outside));
        Directory.Delete(Path.Combine(_dir, "planted"));
    }

    [Fact]
    public void Shortcut_is_named_in_the_language_of_windows()
    {
        var view = Path.Combine(_dir, "Сейф 2");
        Assert.Equal("Safe 2", SafeShortcut.NameFor(view, russian: false));
        Assert.Equal("Сейф 2", SafeShortcut.NameFor(view, russian: true));
        Assert.Equal("Сейф 2", SafeShortcut.NameFor(view, russian: null));
        Assert.Equal("Сейф", SafeShortcut.NameFor(@"C:\Users\Bob\Safe", russian: true));
        Assert.Equal("Bank", SafeShortcut.NameFor(@"C:\Users\Bob\Bank", russian: true));

        var me = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
        SafeShortcut.Place(SafeShortcut.Choose(view, true, me), [1], me, _ => { }, me).Dispose();
        var english = SafeShortcut.Choose(view, false, me);
        SafeShortcut.Place(english, [1], me, _ => { }, me).Dispose();
        SafeShortcut.RemoveOthers(view, english, me);
        Assert.Equal(["Safe 2.lnk"], Directory.GetFiles(_dir, "*.lnk").Select(Path.GetFileName));

        // На английском имени лежит чужое: не трогаем его, подписываем по-русски.
        Assert.Equal(SafeShortcut.PathFor(view), SafeShortcut.Choose(view, false));
    }

    [Fact]
    public void Closed_safe_shows_a_link_that_asks_for_the_pin()
    {
        var directory = Directory.CreateTempSubdirectory("pawsoff-signs").FullName;
        try
        {
            var app = Path.Combine(Environment.SystemDirectory, "notepad.exe");
            var signs = SafeSigns.Create(directory, app, @"C:\Users\Вася\Safe");
            Assert.Equal(["desktop.ini"], signs.Open.Keys);
            Assert.Equal(["desktop.ini", "Safe.lnk"], signs.Closed.Keys);
            Assert.NotEqual(File.ReadAllText(signs.Open["desktop.ini"]), File.ReadAllText(signs.Closed["desktop.ini"]));
            var link = Core.Catalog.ShortcutFile.Parse(File.ReadAllBytes(signs.Closed["Safe.lnk"]));
            Assert.Equal((app, "--open-safe"), (link!.Value.Target, link.Value.Arguments), new IgnoreCase());
            Assert.Single(SafeSigns.Create(directory, Path.Combine(directory, "missing.exe"), "Сейф").Closed);
            Assert.Equal("Сейф.lnk", SafeSigns.LinkName(@"C:\Users\Bob\Сейф 2"));

            // Папку создали по-русски, а Windows английская.
            var english = SafeSigns.Create(directory, app, @"C:\Users\Bob\Сейф 2", russian: false);
            Assert.Contains("Safe.lnk", english.Closed.Keys);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private sealed class IgnoreCase : IEqualityComparer<(string, string)>
    {
        public bool Equals((string, string) x, (string, string) y) => string.Equals(x.Item1, y.Item1, StringComparison.OrdinalIgnoreCase) && x.Item2 == y.Item2;
        public int GetHashCode((string, string) x) => 0;
    }

    [Fact]
    public void FolderIconIsSystemFolderWithPawInCorner()
    {
        var directory = Directory.CreateTempSubdirectory("pawsoff-badge").FullName;
        try
        {
            var ini = FolderBadge.Create(directory);
            Assert.Contains(Path.Combine(directory, "folder.ico") + ",0", File.ReadAllText(ini));
            using var file = File.OpenRead(Path.Combine(directory, "folder.ico"));
            var frames = System.Windows.Media.Imaging.BitmapDecoder.Create(file,
                System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad).Frames;
            Assert.Equal([16, 20, 24, 32, 40, 48, 64, 96, 128, 256], frames.Select(f => f.PixelWidth).Order());
            if (Environment.GetEnvironmentVariable("PAWSOFF_RENDER") is { } render)
                File.Copy(file.Name, Path.Combine(render, "folder.ico"), true);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void BlendKeepsWhatIsUnderTransparentPart()
    {
        byte[] under = [10, 20, 30, 255, 10, 20, 30, 255, 0, 0, 0, 0], over = [9, 9, 9, 0, 200, 100, 50, 255, 200, 100, 50, 128];
        Assert.Equal([10, 20, 30, 255, 200, 100, 50, 255, 200, 100, 50, 128], FolderBadge.Blend(under, over));
    }
}
