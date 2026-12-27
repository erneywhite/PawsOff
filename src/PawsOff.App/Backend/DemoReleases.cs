using PawsOff.Core.Updates;

namespace PawsOff.App.Backend;

/// <summary>Демонстрация в интернет не ходит и ничего не ставит.</summary>
public sealed class DemoReleases : IReleases
{
    public bool CanInstall => true;
    public string Page => "https://github.com/erneywhite/PawsOff/releases";
    public void Clean() { }
    public Task<Release> LatestAsync(CancellationToken stop) => Task.FromResult(new Release(new(9, 9, 9), new(2027, 1, 15), 1, ""));

    public async Task InstallAsync(Release release, IProgress<double> progress, Action started, CancellationToken stop)
    {
        for (var i = 0; i <= 100; i++)
        {
            progress.Report(i / 100.0);
            await Task.Delay(30, stop);
        }
    }
}
