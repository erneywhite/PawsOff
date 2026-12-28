using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using PawsOff.App;
using PawsOff.App.Backend;
using PawsOff.App.ViewModels;
using PawsOff.Core.Updates;
using PawsOff.Setup;

namespace PawsOff.Tests;

/// <summary>Проверка и скачивание с сервера, которому нельзя верить.</summary>
[Collection("Loc")]
public sealed class UpdateTests : IDisposable
{
    private readonly HttpListener _server = new();
    private readonly Dictionary<string, byte[]> _files = [];
    private readonly string _root, _folder = Path.Combine(Path.GetTempPath(), "pawsoff-update-" + Guid.NewGuid().ToString("N"));
    private readonly RSA _rsa = RSA.Create(3072);
    private readonly List<string> _run = [];

    public UpdateTests()
    {
        Loc.Use("ru");
        for (var port = Random.Shared.Next(20000, 40000); ; port++)
        {
            try
            {
                _root = $"http://localhost:{port}/";
                _server.Prefixes.Clear();
                _server.Prefixes.Add(_root);
                _server.Start();
                break;
            }
            catch (HttpListenerException)
            {
            }
        }

        _ = Task.Run(async () =>
        {
            while (_server.IsListening)
            {
                var call = await _server.GetContextAsync();
                try
                {
                    if (_files.TryGetValue(call.Request.Url!.AbsolutePath.TrimStart('/'), out var file))
                        call.Response.OutputStream.Write(file);
                    else
                        call.Response.StatusCode = 404;
                    call.Response.Close();
                }
                catch (HttpListenerException)
                {
                    // Слишком длинный ответ клиент дочитывать не стал.
                }
            }
        });
    }

    public void Dispose()
    {
        _server.Close();
        _rsa.Dispose();
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, true);
    }

    private Releases Client() => new(_root, _folder, [ReleaseTests.KeyOf(_rsa)], exe =>
    {
        Assert.Throws<IOException>(() => File.WriteAllText(exe, "подмена"));
        Assert.ThrowsAny<Exception>(() => File.Delete(exe));
        _run.Add(File.ReadAllText(exe));
        return null;
    });

    private void Publish(string version, string setup = "установщик", string? served = null)
    {
        var bytes = Encoding.UTF8.GetBytes(setup);
        var text = $"pawsoff 1\nversion {version}\ndate 2026-12-27\nsize {bytes.Length}\nsha256 {Convert.ToHexString(SHA256.HashData(bytes))}\n";
        _files["latest/download/release.txt"] = Encoding.UTF8.GetBytes(text);
        _files["latest/download/release.txt.sig"] = Encoding.ASCII.GetBytes(ReleaseTests.Sign(text, _rsa));
        _files[$"download/v{version}/PawsoffSetup.exe"] = Encoding.UTF8.GetBytes(served ?? setup);
    }

    private sealed class Share : IProgress<double>
    {
        public double Last;
        public void Report(double value) => Last = value;
    }

    [Fact]
    public async Task Signed_installer_is_run_and_removed_afterwards()
    {
        Publish("0.2.0");
        var client = Client();
        var release = await client.LatestAsync(default);
        var share = new Share();
        await client.InstallAsync(release, share, () => { }, default);
        Assert.Equal(["установщик"], _run);
        Assert.Equal(1, share.Last);
        Assert.False(Directory.Exists(_folder));
    }

    [Theory]
    [InlineData("устанОвщик")] // тот же размер
    [InlineData("установщик и ещё кое-что")]
    public async Task Other_installer_is_never_run(string served)
    {
        Publish("0.2.0", served: served);
        var client = Client();
        var release = await client.LatestAsync(default);
        await Assert.ThrowsAsync<ForgedReleaseException>(() => client.InstallAsync(release, new Share(), () => { }, default));
        Assert.Empty(_run);
        Assert.False(Directory.Exists(_folder));
    }

    [Theory]
    [InlineData("обрыв")]
    [InlineData("")]
    public async Task Cut_download_is_not_called_a_forgery(string served)
    {
        Publish("0.2.0", served: served);
        var client = Client();
        var release = await client.LatestAsync(default);
        await Assert.ThrowsAsync<IOException>(() => client.InstallAsync(release, new Share(), () => { }, default));
        Assert.Empty(_run);
    }

    [Fact]
    public async Task Release_published_between_two_requests_is_read_again()
    {
        Publish("0.2.0");
        var old = _files["latest/download/release.txt.sig"];
        Publish("0.3.0");
        var fresh = _files["latest/download/release.txt.sig"];
        _files["latest/download/release.txt.sig"] = old;
        var asking = Client().LatestAsync(default);
        await Task.Delay(500);
        _files["latest/download/release.txt.sig"] = fresh;
        Assert.Equal(new(0, 3, 0), (await asking).Version);
    }

    /// <summary>Пустой адрес однажды чуть не ушёл в выпуск, и обновления не работали бы ни у кого.</summary>
    [Fact]
    public void Release_address_is_built_in() =>
        Assert.Equal("https://github.com/erneywhite/PawsOff/releases/latest", new Releases().Page);

    [Fact]
    public async Task Unexpected_error_does_not_kill_the_button()
    {
        var fake = new Fake { Latest = () => throw new InvalidOperationException() };
        var model = new UpdateViewModel(fake, new(0, 1, 0), () => true, () => null, _ => { });
        await model.PressAsync();
        Assert.True(model.CanPress);
        fake.Latest = () => new(new(0, 2, 0), default, 1, "");
        await model.PressAsync();
        fake.Fails = new InvalidOperationException();
        await model.PressAsync();
        Assert.Equal("Обновить", model.Button);
        // Отказ на вопрос Windows о правах: это не ошибка.
        fake.Fails = new System.ComponentModel.Win32Exception(1223);
        await model.PressAsync();
        Assert.Contains("0.2.0", model.Note);
    }

    [Fact]
    public async Task Changed_or_endless_description_is_refused()
    {
        Publish("0.2.0");
        var text = "latest/download/release.txt";
        _files[text] = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(_files[text]).Replace("0.2.0", "9.9.9"));
        await Assert.ThrowsAsync<ForgedReleaseException>(() => Client().LatestAsync(default));
        _files[text] = new byte[5_000_000];
        await Assert.ThrowsAsync<ForgedReleaseException>(() => Client().LatestAsync(default));
        _files.Remove(text);
        await Assert.ThrowsAsync<HttpRequestException>(() => Client().LatestAsync(default));
    }

    private sealed class Fake : IReleases
    {
        public Func<Release> Latest = () => new(new(0, 2, 0), new(2026, 12, 27), 1, "");
        public Exception? Fails;
        public int Asked, Installed, Cleaned;
        public Action During = () => { };
        public void Clean() => Cleaned++;
        public string Page => "страница";
        public Task<Release> LatestAsync(CancellationToken stop) => Task.FromResult(Interlocked.Increment(ref Asked) > 0 ? Latest() : null!);

        public Task InstallAsync(Release release, IProgress<double> progress, Action started, CancellationToken stop)
        {
            Installed++;
            progress.Report(0.5);
            During();
            return Fails is null ? Task.CompletedTask : Task.FromException(Fails);
        }
    }

    [Fact]
    public async Task Asks_once_a_day_and_tells_about_each_version_once()
    {
        var (fake, now, on, told) = (new Fake(), new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero), true, (string?)null);
        var model = new UpdateViewModel(fake, new(0, 1, 0), () => on, () => told, v => told = v, () => now);
        var appeared = new List<string>();
        model.Appeared += v => appeared.Add(v.ToString());

        await model.TickAsync();
        Assert.Equal(0, fake.Asked);
        now += TimeSpan.FromMinutes(2);
        await model.TickAsync();
        await model.TickAsync();
        Assert.Equal(1, fake.Asked);
        Assert.Equal(["0.2.0"], appeared);
        Assert.Equal("Обновить", model.Button);

        now += TimeSpan.FromHours(25);
        await model.TickAsync();
        Assert.Equal(2, fake.Asked);
        Assert.Single(appeared);

        // Часы перевели назад на год: не ждать же его.
        now -= TimeSpan.FromDays(365);
        await model.TickAsync();
        Assert.Equal(3, fake.Asked);

        on = false;
        now += TimeSpan.FromDays(400);
        await model.TickAsync();
        Assert.Equal(3, fake.Asked);
        Assert.Equal(0, fake.Installed);
    }

    [Fact]
    public async Task Older_version_is_not_offered_and_silence_hides_only_a_lost_link()
    {
        var (fake, now) = (new Fake { Latest = () => new(new(0, 1, 0), default, 1, "") }, DateTimeOffset.Now);
        var model = new UpdateViewModel(fake, new(0, 1, 0), () => true, () => null, _ => Assert.Fail("не о чем говорить"), () => now);
        await model.PressAsync();
        Assert.Null(model.Found);
        Assert.StartsWith("Стоит последняя версия", model.Note);

        fake.Latest = () => throw new HttpRequestException();
        now += TimeSpan.FromDays(2);
        await model.TickAsync();
        Assert.StartsWith("Стоит последняя версия", model.Note);
        await model.PressAsync();
        Assert.StartsWith("GitHub не ответил", model.Note);
        fake.Latest = () => throw new ForgedReleaseException("");
        now += TimeSpan.FromDays(2);
        await model.TickAsync();
        Assert.StartsWith("Подпись не сошлась", model.Note);
        Assert.True(model.CanPress);
    }

    [Fact]
    public async Task Broken_program_is_repaired_by_the_same_version_which_is_not_offered_later()
    {
        var fake = new Fake { Latest = () => new(new(0, 1, 0), default, 1, "") };
        var updates = new UpdateViewModel(fake, new(0, 1, 0), () => true, () => null, _ => Assert.Fail("не о чем говорить"));
        IReadOnlyList<SetupFault> faults = [new(FaultKind.FileMissing, "a.dll"), new(FaultKind.FileMissing, "b.dll"), new(FaultKind.ServiceStopped, "PawsOff.Guard")];
        var health = new HealthViewModel(() => faults, updates);
        await health.PressAsync();
        Assert.Contains("пропал a.dll и ещё 1; не работает служба PawsOff.Guard", health.Note);
        Assert.Equal(0, fake.Asked);
        fake.During = () => Assert.False(health.CanPress);
        await health.PressAsync();
        Assert.Equal(1, fake.Installed);
        Assert.Equal("Проверить", updates.Button);
        Assert.True(health.CanPress);

        fake.Latest = () => new(new(0, 0, 9), default, 1, "");
        await health.PressAsync();
        Assert.Equal(1, fake.Installed);
        Assert.StartsWith("На GitHub версия старше", updates.Note);

        faults = [];
        health = new(() => faults, updates);
        await health.PressAsync();
        Assert.StartsWith("Файлы, службы и WinFsp на месте", health.Note);
        Assert.Equal("Проверить", health.Button);
    }

    [Fact]
    public async Task Leftovers_are_removed_but_never_during_the_download()
    {
        var fake = new Fake();
        var model = new UpdateViewModel(fake, new(0, 1, 0), () => false, () => null, _ => { });
        await model.TickAsync();
        Assert.Equal(1, fake.Cleaned);
        await model.PressAsync();
        fake.During = () => model.TickAsync().GetAwaiter().GetResult();
        await model.PressAsync();
        Assert.Equal((1, 1), (fake.Installed, fake.Cleaned));
    }

    [Fact]
    public async Task Failure_leaves_the_button_and_the_news_open_the_page()
    {
        var fake = new Fake();
        var model = new UpdateViewModel(fake, new(0, 1, 0), () => true, () => null, _ => { });
        await model.PressAsync();
        foreach (var (error, text) in new (Exception, string)[]
        {
            (new ForgedReleaseException(""), "Подпись"), (new IOException("", unchecked((int)0x80070070)), "На диске"),
            (new HttpRequestException(), "Скачивание"), (new System.ComponentModel.Win32Exception(5), "Установщик"),
        })
        {
            fake.Fails = error;
            await model.PressAsync();
            Assert.StartsWith(text, model.Note);
            Assert.Equal("Обновить", model.Button);
        }

        var pages = new List<string>();
        model.PageAsked += pages.Add;
        var before = fake.Installed;
        model.OpenPage();
        Assert.Equal(["страница"], pages);
        Assert.Equal(before, fake.Installed);
    }
}
