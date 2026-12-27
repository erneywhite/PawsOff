using PawsOff.Core;
using PawsOff.Hosting;
using PawsOff.Ipc;
using PawsOff.Setup;

namespace PawsOff.App.Backend;

/// <param name="Goes">Удалим и его.</param>
/// <param name="Neighbour">Кому он ещё нужен.</param>
public sealed record DriverFate(bool Goes, string? Neighbour);

/// <summary>Удаление, каким его видит окно.</summary>
public interface IProgramRemoval
{
    int? Mark { get; }

    /// <returns>null, если страж не отвечает, а файлы заперты.</returns>
    Task<RemovalInfo?> LookAsync();
    Task<PinResult> AllowAsync(string pin);
    Task<DriverFate> DriverAsync();
    /// <summary>WinFsp стоит, хотя мы собирались его удалить.</summary>
    bool HasDriver { get; }

    /// <summary>Открыть в самой программе окно, которое расшифровывает сейф: войти в него может только хозяин.</summary>
    bool LeaveSafe();

    SetupResult Run(IReadOnlyList<OpenProgram> open, RemovalWish wish, Action<SetupPart, double> progress, CancellationToken stop);

    IReadOnlyList<RecoveryProblem> Problems { get; }
    IReadOnlyList<string> Left { get; }
    IReadOnlyList<string> Restarted { get; }
    bool IsGuarding { get; }
}

public sealed class ProgramRemoval(string source) : IProgramRemoval, IDisposable
{
    private GuardLink? _link;

    public int? Mark => _link?.Mark;
    public IReadOnlyList<RecoveryProblem> Problems { get; private set; } = [];
    public IReadOnlyList<string> Left { get; private set; } = [];
    public IReadOnlyList<string> Restarted { get; private set; } = [];

    /// <summary>Охрану снимают вместе с самозащитой.</summary>
    public bool IsGuarding => UpdateInstall.IsHealthy && !UpdateInstall.IsUnlocked;

    public bool HasDriver => WinFspDriver.Installed() is not null;

    public Task<DriverFate> DriverAsync() => Task.Run(() => new DriverFate(WinFspDriver.IsOursAlone(out var neighbour), neighbour));

    public async Task<RemovalInfo?> LookAsync()
    {
        if (_link is not null && await _link.AskRemovalAsync() is { } known)
            return known;
        Drop();
        // После аварийного выхода страж не нужен. Но если папку тогда вернуть не вышло, вернёт её только он.
        _link = await Task.Run(() => ProgramUpdate.ConnectAsync(needed: () => ProgramData.OfThisComputer().Kept().Count > 0));
        if (_link is not null)
            return await _link.AskRemovalAsync();
        return await Task.Run(() => UpdateInstall.IsUnlocked) ? new RemovalInfo(0, false, [], false, null) : null;
    }

    public async Task<PinResult> AllowAsync(string pin) => _link is null ? new(PinOutcome.Ok) : await _link.AllowRemovalAsync(pin);

    public bool LeaveSafe() => UserLaunch.Start(FreshInstall.App, "--leave-safe");

    public SetupResult Run(IReadOnlyList<OpenProgram> open, RemovalWish wish, Action<SetupPart, double> progress, CancellationToken stop)
    {
        var exit = new ProgramExit(open);
        void Recheck(SetupContext context)
        {
            if (_link?.AskRemovalAsync().GetAwaiter().GetResult() is not { } now)
                return;
            if (now.SafeOpen)
                throw new SetupException(SetupProblem.SafeOpen, "сейф открыт");
            // Сейф завели, пока окно было открыто: о нём человека ещё не спрашивали. При повторе сейф уже отпущен, и страж о нём молчит.
            if (now.SafePlace is not null && now.SafePlace != wish.Safe)
                throw new SetupException(SetupProblem.SafeOpen, "сейф появился");
            exit.Quit(context, now.Open);
        }

        var removal = new RemovalInstall(source, _link, exit.Quit, Recheck, data => UserLaunch.Start(FreshInstall.App, data ? "--forget-all" : "--forget"), exit.Restart);
        var result = removal.Run(wish, progress, stop);
        (Problems, Left, Restarted) = (removal.Problems, removal.Left, exit.Restarted);
        Drop();
        return result;
    }

    private void Drop()
    {
        _link?.Dispose();
        _link = null;
    }

    public void Dispose() => Drop();
}

/// <summary>
/// Что Pawsoff оставил в профиле человека: ссылка в Проводнике, пункты меню, параметр запуска Discord. Работает от имени
/// самого человека: удаляющий может быть другим пользователем.
/// shortcut: у остальных пользователей этого компьютера ссылки останутся; понадобится, пройти по их веткам реестра.
/// </summary>
public static class ProfileTraces
{
    /// <param name="settings">И настройки окна.</param>
    public static void Forget(bool settings)
    {
        new SidebarLink().Sync(null, "", "");
        new SafeMenu().Sync(null, "", "");
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PawsOff");
        var file = Path.Combine(folder, "app.json");
        // Параметр убираем, только если ставили его мы.
        if (File.Exists(file) && SettingsFile.Load<AppSettings>(file) is { PhoenixKey: true } known && PhoenixStart.ForThisUser().RemoveKey().Count == 0 && !settings)
            SettingsFile.Save(file, known with { PhoenixKey = false });
        try
        {
            if (settings && Directory.Exists(folder))
                Directory.Delete(folder, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Настройки окна никому не мешают.
        }

        MenuPackage.Remove();
    }
}
