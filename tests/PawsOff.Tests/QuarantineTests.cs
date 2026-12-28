using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using PawsOff.App;
using PawsOff.App.Backend;
using PawsOff.App.ViewModels;
using PawsOff.Core;
using PawsOff.Ipc;
using PawsOff.Protection;

namespace PawsOff.Tests;

[Collection("Loc")]
public sealed class QuarantineTests : IDisposable
{
    private static readonly SafeOwner Someone = new(WindowsIdentity.GetCurrent().User!.Value, 1), Other = new("S-1-5-21-2", 2);
    private readonly TempFolder _folder = new();
    private readonly List<Process> _started = [];
    private readonly string _store, _home;

    public QuarantineTests()
    {
        (_store, _home) = (_folder.File("q"), _folder.File("home"));
        Directory.CreateDirectory(_store);
        Directory.CreateDirectory(_home);
    }

    public void Dispose()
    {
        foreach (var process in _started)
        {
            try
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(3000);
            }
            catch (InvalidOperationException)
            {
            }

            process.Dispose();
        }

        _folder.Dispose();
    }

    private QuarantineStore Store() => new(_store, token: _ => WindowsIdentity.GetCurrent().AccessToken, exists: _ => true);

    private QuarantinedFile Put(QuarantineStore store, string name = "tool.exe", string body = "body", SafeOwner? owner = null)
    {
        store.Put(new MemoryStream(Encoding.ASCII.GetBytes(body)), Path.Combine(_home, name), (owner ?? Someone).Sid);
        return store.FilesOf((owner ?? Someone).Sid)[0];
    }

    [Fact]
    public void Everyone_sees_and_touches_only_their_own_files()
    {
        var store = Store();
        var (mine, theirs) = (Put(store, "mine.exe", "a"), Put(store, "theirs.exe", "b", Other));
        store.Put(new MemoryStream([1]), Path.Combine(_home, "service.exe"), null);
        string[] Seen(string? sid) => [.. store.FilesOf(sid).Select(f => Path.GetFileName(f.Path)).Order()];
        Assert.Equal(["mine.exe", "service.exe"], Seen(Someone.Sid));
        Assert.Equal(["service.exe", "theirs.exe"], Seen(Other.Sid));
        Assert.Equal(["service.exe"], Seen(null));

        Assert.Equal(QuarantineProblem.Gone, store.Return(Someone, theirs.Id, null, false).Problem);
        Assert.Equal(QuarantineProblem.Gone, store.Delete(Someone.Sid, theirs.Id).Problem);
        Assert.Equal(QuarantineProblem.Gone, store.Delete(null, mine.Id).Problem);
        Assert.Empty(Directory.GetFiles(_home));
        // После перезапуска стража хозяин тот же.
        Assert.Equal(2, Store().FilesOf(Someone.Sid).Count);

        // Учётной записи больше нет: файл достаётся тем, кто остался.
        var later = new QuarantineStore(_store, exists: sid => sid != Other.Sid);
        Assert.Equal(3, later.FilesOf(Someone.Sid).Count);
        Assert.Null(later.Delete(Someone.Sid, theirs.Id).Problem);
    }

    [Fact]
    public void Wish_not_to_freeze_belongs_to_one_person()
    {
        var exe = Path.Combine(_home, "loader.exe");
        File.WriteAllBytes(exe, [.. File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, "cmd.exe")), 0]);
        var store = Store();
        void Take(string? owner)
        {
            using var file = File.OpenRead(exe);
            store.Put(file, exe, owner);
        }

        void Wish(SafeOwner owner)
        {
            Take(owner.Sid);
            Assert.Null(store.Return(owner, store.FilesOf(owner.Sid).Single(f => !f.Returned).Id, null, calm: true).Problem);
        }

        // Файл остался от удалённой учётной записи, а просьба уже моя.
        Take(Other.Sid);
        var left = new QuarantineStore(_store, token: _ => WindowsIdentity.GetCurrent().AccessToken, exists: sid => sid != Other.Sid);
        Assert.Null(left.Return(Someone, left.FilesOf(Someone.Sid).Single().Id, null, calm: true).Problem);
        Assert.Single(Store().FilesOf(Someone.Sid));
        Assert.Null(store.Delete(Someone.Sid, Store().FilesOf(Someone.Sid).Single().Id).Problem);

        var process = Run(exe);
        bool Calm() => store.IsCalm(exe, process.Id, process.SafeHandle);
        Wish(Other);
        Assert.False(Calm());
        Wish(Someone);
        Assert.True(Calm());

        // У другого файл снова в карантине: моей просьбы это не отменяет.
        Take(Other.Sid);
        Assert.True(Calm());
        Assert.False(Assert.Single(store.FilesOf(Other.Sid)).Returned);
        Take(Someone.Sid);
        Assert.False(Calm());
    }

    [Fact]
    public void Owner_of_a_program_is_who_runs_it()
    {
        var process = Run(Path.Combine(Environment.SystemDirectory, "cmd.exe"));
        Assert.Equal(Someone.Sid, Processes.PersonOf(process.Id, process.SafeHandle));
        Assert.True(Processes.HasProfile(Someone.Sid));
        Assert.False(Processes.HasProfile(Other.Sid));
    }

    [Fact]
    public void Returned_file_is_the_same_marked_and_overwrites_nothing()
    {
        var store = Store();
        var changes = 0;
        store.Changed += () => changes++;
        var file = Put(store);
        var place = Path.Combine(_home, "tool.exe");
        File.WriteAllText(place, "чужой");

        var result = store.Return(Someone, file.Id, null, calm: false);
        Assert.Equal((null, Path.Combine(_home, "tool (2).exe")), (result.Problem, result.Path));
        Assert.Equal("body", File.ReadAllText(result.Path!));
        Assert.Contains("ZoneId=3", File.ReadAllText(result.Path + ":Zone.Identifier"));
        Assert.Equal("чужой", File.ReadAllText(place));
        Assert.Empty(store.FilesOf(Someone.Sid));
        Assert.Empty(Directory.GetFiles(_store));
        Assert.Equal(2, changes);
        Assert.Equal(QuarantineProblem.Gone, store.Return(Someone, file.Id, null, false).Problem);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Returned_file_is_not_offered_again_when_its_copy_cannot_be_removed(bool calm)
    {
        var store = Store();
        var file = Put(store);
        // Антивирус читает копию и удалить её не даёт.
        using (new FileStream(Path.Combine(_store, file.Id + ".bin"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Null(store.Return(Someone, file.Id, null, calm).Problem);
            Assert.Equal(calm, store.FilesOf(Someone.Sid) is [{ Returned: true }]);
            Assert.Equal(calm ? 1 : 0, store.FilesOf(Someone.Sid).Count);
            Assert.Equal(QuarantineProblem.Gone, store.Return(Someone, file.Id, null, calm).Problem);
        }

        Assert.Single(Directory.GetFiles(_home));
        // Снова в карантине: прежняя просьба уходит вместе с копией.
        Put(store);
        Assert.False(Assert.Single(store.FilesOf(Someone.Sid)).Returned);
        Assert.Equal(calm ? 2 : 3, Directory.GetFiles(_store).Length);
    }

    [Fact]
    public void Damaged_file_or_missing_folder_stays_in_quarantine()
    {
        var store = Store();
        var file = Put(store);
        Assert.Equal(QuarantineProblem.Place, store.Return(Someone, file.Id, Path.Combine(_home, "нет"), false).Problem);
        Assert.Equal(QuarantineProblem.Place, store.Return(Someone, file.Id, "relative", false).Problem);
        Assert.Equal(QuarantineProblem.Place, store.Return(Someone, file.Id, @"\\.\C:\", false).Problem);
        Assert.Equal(QuarantineProblem.Failed, new QuarantineStore(_store, token: _ => null).Return(Someone, file.Id, null, false).Problem);

        File.WriteAllText(Path.Combine(_store, file.Id + ".bin"), "else");
        Assert.Equal(QuarantineProblem.Damaged, store.Return(Someone, file.Id, null, false).Problem);
        Assert.Empty(Directory.GetFiles(_home));
        Assert.Single(store.FilesOf(Someone.Sid));
        Assert.Null(store.Delete(Someone.Sid, file.Id).Problem);
        Assert.Empty(Directory.GetFiles(_store));
    }

    [Fact]
    public void Names_from_the_pipe_never_leave_the_folder()
    {
        var secret = _folder.File("secret");
        File.WriteAllText(secret + ".json", """{"ImagePath":"C:\\a.exe","Sha256":"","Size":0}""");
        File.WriteAllText(secret + ".bin", "");
        Assert.Equal(QuarantineProblem.Gone, Store().Delete(Someone.Sid, @"..\secret").Problem);
        Assert.Equal(QuarantineProblem.Gone, Store().Return(Someone, @"..\secret", _home, false).Problem);
        Assert.True(File.Exists(secret + ".bin"));
    }

    [Fact]
    public void Files_quarantined_by_released_versions_are_listed()
    {
        var id = Guid.NewGuid().ToString("N");
        File.WriteAllText(Path.Combine(_store, id + ".bin"), "abc");
        File.WriteAllText(Path.Combine(_store, id + ".json"),
            $$"""{"ImagePath":"C:\\Users\\demo\\Downloads\\old.exe","Sha256":"{{Convert.ToHexString(SHA256.HashData("abc"u8))}}","Time":"2026-12-24T12:00:00.5+02:00","Size":3}""");
        // Чужое и недописанное списку не мешает.
        File.WriteAllText(Path.Combine(_store, "junk.json"), "{");
        File.WriteAllText(Path.Combine(_store, Guid.NewGuid().ToString("N") + ".bin"), "");
        var store = Store();
        var file = Assert.Single(store.FilesOf(Someone.Sid));
        Assert.Equal((id, @"C:\Users\demo\Downloads\old.exe", 3L, false), (file.Id, file.Path, file.Size, file.Returned));
        Assert.Equal("abc", File.ReadAllText(store.Return(Someone, id, _home, false).Path!));
    }

    private Process Run(string exe)
    {
        var process = Process.Start(new ProcessStartInfo(exe, "/c ping -n 30 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        _started.Add(process);
        return process;
    }

    [Fact]
    public void Calm_file_is_refused_but_not_frozen_until_it_attacks_the_guard()
    {
        // Копия cmd с испорченной подписью.
        var exe = Path.Combine(_home, "loader.exe");
        File.WriteAllBytes(exe, [.. File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, "cmd.exe")), 0]);
        var store = Store();
        using var incidents = new Incidents(new GuardSettings(), new FirstSeen(_folder.File("seen.txt")), store);
        var denied = new System.Collections.Concurrent.ConcurrentQueue<DenialAttempt>();
        incidents.Denied += denied.Enqueue;
        bool IsFrozen(Process p) => incidents.Frozen.Any(f => f.Pid == p.Id);
        void Reach(Process p) => incidents.Report(p.Id, new Rejection(DenialReason.OtherProgram), "telegram", @"C:\u\key_datas");
        void Reported(Process p, bool frozen) => Assert.True(SpinWait.SpinUntil(() => denied.Any(d => d.Process.Pid == p.Id && d.Frozen == frozen), 5000));

        var first = Run(exe);
        Reach(first);
        Assert.True(IsFrozen(first));
        Reported(first, frozen: true);
        Assert.Equal(GuardActionResult.Ok, incidents.Apply(incidents.Frozen.Single(f => f.Pid == first.Id), UserDecision.Quarantine));
        Assert.False(File.Exists(exe));

        Assert.Equal(exe, store.Return(Someone, store.FilesOf(Someone.Sid)[0].Id, null, calm: true).Path);
        Assert.True(Assert.Single(store.FilesOf(Someone.Sid)).Returned);
        var second = Run(exe);
        Reach(second);
        Reported(second, frozen: false);
        Assert.False(IsFrozen(second));

        // Другое содержимое под тем же именем просьбы не касается.
        var other = Path.Combine(_home, "other.exe");
        File.WriteAllBytes(other, [.. File.ReadAllBytes(exe), 1]);
        var third = Run(other);
        Reach(third);
        Assert.True(IsFrozen(third));

        // Нападение на самого сторожа просьба не прощает.
        Assert.True(incidents.Accuse(new(second.Id, ProcessClock.Of(second.Id)!.Value), "guard.exe"));
        Assert.True(IsFrozen(second));
        Assert.Equal(GuardActionResult.Ok, incidents.Apply(incidents.Frozen.Single(f => f.Pid == second.Id), UserDecision.Quarantine));
        // И забывается, раз он снова в карантине.
        Assert.False(Assert.Single(store.FilesOf(Someone.Sid)).Returned);
    }

    [Fact]
    public async Task Only_the_right_pin_returns_a_file()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var access = new AccessGate(_folder.File("access.json"), iterations: 1);
        var key = access.SetPin(null, "4071").RecoveryKey!;
        access.ConfirmRecoveryKey(key);
        var store = Store();
        var theirs = Put(store, "theirs.exe", owner: Other);
        var file = Put(store);
        var name = "PawsOff.test." + Guid.NewGuid().ToString("N");
        var serving = new PinServer(access, new Anyone(), name) { Quarantine = store }.RunAsync(stop.Token);
        using var window = new PinClient(name, requireSystemServer: false);
        var lists = new System.Collections.Concurrent.ConcurrentQueue<IReadOnlyList<QuarantinedFile>?>();
        window.QuarantineChanged += lists.Enqueue;
        window.Start();
        Assert.True(SpinWait.SpinUntil(() => lists.Any(l => l is [{ } only] && only == file), 10_000));

        var wrong = await window.ReturnFileAsync("1704", file.Id, null, false);
        Assert.Equal((PinOutcome.Wrong, (QuarantineOutcome?)null), (wrong.Pin.Outcome, wrong.Outcome));
        Assert.Empty(Directory.GetFiles(_home));
        var right = await window.ReturnFileAsync("4071", file.Id, null, false);
        Assert.Equal((null, file.Path), (right.Outcome!.Problem, right.Outcome.Path));
        Assert.True(SpinWait.SpinUntil(() => lists.Last() is [], 5000));

        var second = Put(store, "second.exe");
        Assert.Null((await window.DeleteFileAsync(second.Id)).Outcome!.Problem);
        Assert.Empty(store.FilesOf(Someone.Sid));
        Assert.Equal(QuarantineProblem.Gone, (await window.DeleteFileAsync(theirs.Id)).Outcome!.Problem);
        Assert.Equal(QuarantineProblem.Gone, (await window.ReturnFileAsync("4071", theirs.Id, null, false)).Outcome!.Problem);
        Assert.Equal(theirs, Assert.Single(store.FilesOf(Other.Sid)));
        Assert.DoesNotContain(lists, l => l is not null && l.Contains(theirs));
        await stop.CancelAsync();
        await serving;
    }

    private sealed class Anyone : IClientVerifier
    {
        public bool Verify(System.IO.Pipes.NamedPipeServerStream pipe) => true;
    }

    private sealed class FakeClient : IQuarantineClient
    {
        public List<string> Deleted { get; } = [];
        public event Action<IReadOnlyList<QuarantinedFile>?>? QuarantineChanged { add { } remove { } }
        public Task<QuarantineResult> ReturnFileAsync(string pin, string id, string? folder, bool calm) => throw new NotSupportedException();

        public Task<QuarantineResult> DeleteFileAsync(string id)
        {
            Deleted.Add(id);
            return Task.FromResult(new QuarantineResult(new(PinOutcome.Ok), new(null)));
        }
    }

    [Fact]
    public async Task Double_click_does_not_delete()
    {
        Loc.Use("ru");
        var client = new FakeClient();
        var now = 0L;
        var model = new QuarantineViewModel(client) { Settle = TimeSpan.FromMilliseconds(300), Clock = () => now };
        model.Set(DemoQuarantine.Samples(DateTimeOffset.Now));
        model.Selected = model.Rows[0];
        for (var i = 0; i < 6; i++)
        {
            await model.DeleteAsync();
            now += 100;
        }

        Assert.Empty(client.Deleted);
        Assert.Equal(Loc.T("Quarantine_SureNote"), model.SureNote);
        now += 300;
        await model.DeleteAsync();
        Assert.Equal(["a"], client.Deleted);
    }

    [Fact]
    public void New_file_in_the_list_keeps_the_choice()
    {
        Loc.Use("ru");
        var model = new QuarantineViewModel(new FakeClient());
        var files = DemoQuarantine.Samples(DateTimeOffset.Now);
        model.Set(files);
        // Так список на экране отвечает на очистку строк.
        model.Rows.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
                model.Selected = null;
        };
        model.Selected = model.Rows[0];
        model.Calm = true;
        model.Set([files[0] with { Id = "new" }, .. files]);
        Assert.Equal(("a", true), (model.Selected?.File.Id, model.Calm));

        // Страж перезапустился: без связи выбирать нечего, а потом всё как было.
        model.Set(null);
        Assert.False(model.HasSelection);
        model.Set(null);
        model.Set(files);
        Assert.Equal(("a", true), (model.Selected?.File.Id, model.Calm));
        model.Set(null);
        model.Set([.. files.Skip(1)]);
        Assert.Equal((false, false), (model.HasSelection, model.Calm));
        model.Set(files);
        Assert.False(model.HasSelection);
    }

    [Fact]
    public void Wish_that_was_not_saved_is_told()
    {
        Loc.Use("ru");
        var store = Store();
        var file = Put(store);
        // Карточку не записать: на месте черновика папка.
        var draft = Directory.CreateDirectory(Path.Combine(_store, file.Id + ".json.new"));
        var result = store.Return(Someone, file.Id, null, calm: true);
        Assert.Equal((null, file.Path, true), (result.Problem, result.Path, result.Forgot));
        Assert.Equal("body", File.ReadAllText(file.Path));
        Assert.Empty(store.FilesOf(Someone.Sid));
        draft.Delete();
        Assert.Empty(Directory.GetFiles(_store));

        var model = new QuarantineViewModel(new FakeClient()) { FolderExists = _ => true };
        model.Asked += asked => asked.Told(result);
        model.Set([file]);
        model.Selected = model.Rows[0];
        model.Return();
        Assert.Equal(Loc.F("Quarantine_DoneForgot", file.Path), model.Message);
    }

    [Fact]
    public void Leftovers_of_broken_writes_are_swept()
    {
        var store = Store();
        var whole = Put(store);
        var calm = Put(store, "calm.exe", "calm");
        using (new FileStream(Path.Combine(_store, calm.Id + ".bin"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Null(store.Return(Someone, calm.Id, null, calm: true).Problem);
        string New() => Path.Combine(_store, Guid.NewGuid().ToString("N"));
        var unreadable = New();
        foreach (var name in new[] { New() + ".bin", New() + ".json.new", unreadable + ".bin", unreadable + ".json" })
            File.WriteAllText(name, "");

        Store().Sweep();
        Assert.Equal(new[] { whole.Id + ".bin", whole.Id + ".json", calm.Id + ".json", Path.GetFileName(unreadable) + ".bin", Path.GetFileName(unreadable) + ".json" }.Order(),
            Directory.GetFiles(_store).Select(Path.GetFileName).Order());
        Assert.Equal("body", File.ReadAllText(Store().Return(Someone, whole.Id, null, calm: false).Path!));
        new QuarantineStore(Path.Combine(_store, "нет")).Sweep();
    }

    [Fact]
    public void File_that_was_not_saved_is_not_listed()
    {
        var store = Store();
        Assert.Throws<IOException>(() => store.Put(new Torn(), Path.Combine(_home, "torn.exe"), null));
        Assert.Empty(store.FilesOf(Someone.Sid));
        Assert.Empty(Directory.GetFiles(_store));
    }

    private sealed class Torn() : MemoryStream(new byte[8])
    {
        public override void CopyTo(Stream destination, int bufferSize)
        {
            destination.WriteByte(1);
            throw new IOException();
        }
    }

    [Fact]
    public async Task Tab_asks_for_a_folder_when_the_old_one_is_no_good_and_twice_before_deleting()
    {
        Loc.Use("ru");
        var client = new FakeClient();
        var model = new QuarantineViewModel(client) { FolderExists = f => f.EndsWith("Downloads", StringComparison.Ordinal), PickFolder = () => @"D:\Back", Settle = TimeSpan.Zero };
        var asked = new List<ReturnRequest>();
        model.Asked += asked.Add;
        model.Set(DemoQuarantine.Samples(DateTimeOffset.Now));

        model.Selected = model.Rows[0];
        model.Calm = true;
        model.Return();
        Assert.Equal(("a", null, true), (asked[0].Id, asked[0].Folder, asked[0].Calm));
        asked[0].Told(new(QuarantineProblem.Place));
        Assert.Equal(Loc.T("Problem_QuarantinePlace"), model.Message);
        model.Return();
        Assert.Equal((@"D:\Back", @"D:\Back"), (asked[1].Folder, asked[1].Place));
        Assert.Equal(model.Rows[0].Folder, asked[0].Place);
        asked[1].Told(new(null, @"D:\Back\mod_manager.exe"));
        Assert.Contains(@"D:\Back\mod_manager.exe", model.Message);

        // Папки уже нет: место спрашиваем сразу. Галочка с прошлого файла не переходит.
        model.Selected = model.Rows[1];
        Assert.False(model.Calm);
        model.Return();
        Assert.Equal(@"D:\Back", asked[2].Folder);
        model.PickFolder = () => null;
        model.Return();
        Assert.Equal(3, asked.Count);

        await model.DeleteAsync();
        Assert.Empty(client.Deleted);
        await model.DeleteAsync();
        Assert.Equal(["b"], client.Deleted);

        model.Selected = model.Rows[2];
        Assert.False(model.CanReturn);
        await model.DeleteAsync();
        Assert.Equal(["b", "c"], client.Deleted);

        foreach (var problem in typeof(QuarantineProblem).GetFields())
            Assert.NotEqual("Problem_" + problem.GetValue(null), Loc.T("Problem_" + problem.GetValue(null)));
    }
}
