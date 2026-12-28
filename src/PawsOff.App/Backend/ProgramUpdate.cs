using PawsOff.Core;
using PawsOff.Hosting;
using PawsOff.Ipc;
using PawsOff.Setup;

namespace PawsOff.App.Backend;

/// <summary>Обновление, каким его видит окно установщика.</summary>
public interface IProgramUpdate
{
    /// <summary>null, если от прежней версии не осталось файлов.</summary>
    Version? From { get; }
    Version To { get; }

    /// <summary>Метка человека, известна после первого <see cref="LookAsync"/>.</summary>
    int? Mark { get; }

    /// <summary>Нужен ли PIN и что запущено. Связь со стражем поднимает сам.</summary>
    /// <returns>null, если страж не отвечает, а файлы заперты. С номером 0, если спросить некого: что запущено, неизвестно.</returns>
    Task<UpdateInfo?> LookAsync();

    Task<PinResult> AllowAsync(string pin);

    /// <summary>Страж не запускается: открыть файлы ключом восстановления.</summary>
    Task<KeyOutcome> UnlockAsync(string key);

    SetupResult Run(IReadOnlyList<OpenProgram> open, Action<SetupPart, double> progress, CancellationToken stop);

    /// <summary>Работают ли сейчас службы, прежние или новые.</summary>
    bool IsGuarding { get; }

    /// <summary>Кого запустил снова.</summary>
    IReadOnlyList<string> Restarted { get; }
}

public sealed class ProgramUpdate(string source) : IProgramUpdate, IDisposable
{
    private static readonly TimeSpan FirstLimit = TimeSpan.FromSeconds(8), StartLimit = TimeSpan.FromSeconds(40);
    private GuardLink? _link;

    public Version? From { get; } = UpdateInstall.Installed();
    public Version To => UpdateInstall.Ours;
    public bool IsGuarding => UpdateInstall.IsHealthy;
    public int? Mark => _link?.Mark;
    public IReadOnlyList<string> Restarted { get; private set; } = [];

    public async Task<UpdateInfo?> LookAsync()
    {
        if (_link is not null && await _link.AskAsync() is { } known)
            return known;
        Drop();
        _link = await Task.Run(() => ConnectAsync());
        if (_link is not null)
            return await _link.AskAsync();
        return await Task.Run(() => UpdateInstall.IsUnlocked) ? new UpdateInfo(0, false, []) : null;
    }

    /// <param name="needed">Нужен ли страж, хотя самозащита и снята.</param>
    internal static async Task<GuardLink?> ConnectAsync(Func<bool>? needed = null)
    {
        if (!ServiceControl.IsRunning(ServiceNames.Guard))
        {
            // Без самозащиты страж для обновления не нужен. После аварийного выхода запускать его рано.
            if (UpdateInstall.IsUnlocked && needed?.Invoke() != true)
                return null;
            try
            {
                ServiceControl.Launch(ServiceNames.Guard, StartLimit);
            }
            catch (Exception ex) when (ex is SetupException or System.ComponentModel.Win32Exception)
            {
                return null;
            }
        }

        return await GuardLink.ConnectAsync(UpdateInstall.GuardExe, FirstLimit);
    }

    public async Task<PinResult> AllowAsync(string pin) =>
        _link is null ? new(PinOutcome.Ok) : await _link.PrepareAsync(pin);

    public Task<KeyOutcome> UnlockAsync(string key) => Task.Run(() =>
    {
        Directory.CreateDirectory(FreshInstall.LogFolder);
        using var log = new ServiceLog(FreshInstall.LogFile);
        return KeyUnlock.RunAsync(source, key, log.Write).GetAwaiter().GetResult();
    });

    public SetupResult Run(IReadOnlyList<OpenProgram> open, Action<SetupPart, double> progress, CancellationToken stop)
    {
        var exit = new ProgramExit(open);
        void Recheck(SetupContext context)
        {
            if (_link?.AskAsync().GetAwaiter().GetResult() is not { } now)
                return;
            if (now.SafeOpen)
                throw new SetupException(SetupProblem.SafeOpen, "сейф открыт");
            // Программа запустилась снова, пока мы копировали файлы: Discord и Steam так умеют.
            exit.Quit(context, now.Open);
        }

        var result = new UpdateInstall(source, _link, exit.Quit, Recheck, exit.Restart).Run(progress, stop);
        Restarted = exit.Restarted;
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
