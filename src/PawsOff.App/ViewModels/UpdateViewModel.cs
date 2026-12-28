using PawsOff.App.Backend;
using PawsOff.Core.Updates;

namespace PawsOff.App.ViewModels;

/// <summary>
/// Строка «Обновления» в настройках. Сама только спрашивает, вышла ли новая версия; скачивает и ставит по кнопке, а PIN
/// потом спросит установщик.
/// </summary>
public sealed class UpdateViewModel(IReleases releases, Version current, Func<bool> isOn, Func<string?> told, Action<string> tell, Func<DateTimeOffset>? now = null) : ViewModelBase
{
    public static readonly TimeSpan Every = TimeSpan.FromDays(1), AfterFailure = TimeSpan.FromHours(1);

    private enum Step { Idle, Checking, Latest, Found, Loading, Installing }

    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.Now);
    private Step _step;
    private Release? _found;
    private string? _problem;
    private DateTimeOffset _checkedAt;
    private DateTimeOffset? _next;
    private int _percent;
    private CancellationTokenSource? _stop;

    /// <summary>Вышла версия, о которой ещё не говорили.</summary>
    public event Action<Version>? Appeared;

    /// <summary>Открыть страницу выпуска в браузере.</summary>
    public event Action<string>? PageAsked;

    public Version? Found => _found?.Version;

    public string Note => _problem is { } problem ? Loc.T(problem) : _step switch
    {
        Step.Checking => Loc.T("Release_Checking"),
        Step.Latest => Loc.F("Release_Latest", current, _checkedAt.LocalDateTime.ToString("t", Loc.Culture)),
        Step.Found => Loc.F("Release_Found", _found!.Version, _found.Date.ToString(Loc.Culture.DateTimeFormat.MonthDayPattern, Loc.Culture), current),
        Step.Loading => Loc.F("Release_Loading", _found!.Version, _percent),
        Step.Installing => Loc.T("Release_Installing"),
        _ => Loc.F("Release_Idle", current),
    };

    public string Button => Loc.T(_step switch
    {
        Step.Loading => "Release_Cancel",
        Step.Found => "Release_Install",
        _ => "Release_Check",
    });

    public bool CanPress => _step is not (Step.Checking or Step.Installing);

    /// <summary>Не спрашиваем GitHub, не качаем и не ставим.</summary>
    public bool IsFree => _step is Step.Idle or Step.Latest or Step.Found;

    private void Go(Step step, string? problem = null)
    {
        (_step, _problem) = (step, problem);
        Raise();
    }

    /// <summary>Звать время от времени: сама решает, пора ли.</summary>
    public async Task TickAsync()
    {
        // Установщик закрыл прошлое окно раньше, чем закрыли его самого: скачанное убираем мы.
        if (_step is not (Step.Loading or Step.Installing))
            releases.Clean();
        // Первую минуту после запуска не мешаем: в это время поднимаются служба и программы.
        _next ??= _now() + TimeSpan.FromMinutes(1);
        if (!isOn() || _now() < _next && _next - _now() <= Every || _step is Step.Checking or Step.Loading or Step.Installing)
            return;
        await CheckAsync(asked: false);
    }

    public async Task PressAsync()
    {
        switch (_step)
        {
            case Step.Loading:
                _stop?.Cancel();
                break;
            case Step.Found:
                await InstallAsync();
                break;
            case Step.Idle or Step.Latest:
                await CheckAsync(asked: true);
                break;
        }
    }

    /// <summary>Поставить, если есть что. Из уведомления.</summary>
    public Task InstallNowAsync() => _step == Step.Found ? PressAsync() : Task.CompletedTask;

    /// <summary>Скачать установщик и открыть его, даже если версия та же: он сверит файлы и починит.</summary>
    public async Task RepairAsync()
    {
        if (!IsFree)
            return;
        Go(Step.Checking);
        try
        {
            var latest = await releases.LatestAsync(CancellationToken.None);
            if (latest.Version < current)
            {
                Go(Step.Idle, "Release_Older");
                return;
            }

            _found = latest;
        }
        catch (Exception ex)
        {
            Go(Step.Idle, ex is ForgedReleaseException ? "Release_Forged" : "Release_NoLink");
            return;
        }

        await InstallAsync();
    }

    public void OpenPage() => PageAsked?.Invoke(releases.Page);

    private async Task CheckAsync(bool asked)
    {
        var (before, problem) = (_step, _problem);
        // И при проверке без просьбы: иначе кнопка выглядела бы живой, а нажатие пропадало.
        Go(Step.Checking);
        try
        {
            var latest = await releases.LatestAsync(CancellationToken.None);
            (_checkedAt, _next) = (_now(), _now() + Every);
            // Версия не новее нашей: старую с известными дырами не предложат, даже если на GitHub её вернут.
            _found = latest.Version > current ? latest : null;
            Go(_found is null ? Step.Latest : Step.Found);
            if (_found is { } found && told() != found.Version.ToString())
            {
                tell(found.Version.ToString());
                if (!asked)
                    Appeared?.Invoke(found.Version);
            }
        }
        // Любая ошибка: иначе кнопка осталась бы мёртвой до перезапуска.
        catch (Exception ex)
        {
            _next = _now() + AfterFailure;
            // Нет сети, а человек ни о чём не просил: молчим. О поддельной подписи говорим всегда.
            Go(before,
                ex is ForgedReleaseException ? "Release_Forged" : asked ? "Release_NoLink" : problem);
        }
    }

    private async Task InstallAsync()
    {
        using var stop = _stop = new();
        // При починке версия та же, и предлагать её потом как новую нельзя.
        var after = _found!.Version > current ? Step.Found : Step.Idle;
        _percent = 0;
        Go(Step.Loading);
        var context = SynchronizationContext.Current;
        void Post(Action act)
        {
            if (context is null)
                act();
            else
                context.Post(_ => act(), null);
        }

        try
        {
            await releases.InstallAsync(_found!, new Steps(share => Post(() => Loaded(share))), () => Post(() => Go(Step.Installing)), stop.Token);
            // Мы всё ещё работаем: установщик закрыли, ничего не поставив.
            Go(after);
        }
        // 1223: на вопрос Windows о правах администратора ответили «Нет».
        catch (Exception ex) when (ex is OperationCanceledException && stop.IsCancellationRequested || ex is System.ComponentModel.Win32Exception { NativeErrorCode: 1223 })
        {
            Go(after);
        }
        catch (Exception ex)
        {
            Go(after, ex switch
            {
                ForgedReleaseException => "Release_Forged",
                IOException { HResult: var code } when (code & 0xFFFF) is 0x70 or 0x27 => "Release_NoSpace",
                UnauthorizedAccessException or System.ComponentModel.Win32Exception => "Release_NotStarted",
                _ => "Release_Broken",
            });
        }
        finally
        {
            _stop = null;
        }
    }

    private void Loaded(double share)
    {
        var percent = (int)(share * 100);
        if (_step != Step.Loading || percent == _percent)
            return;
        _percent = percent;
        Raise(nameof(Note));
    }

    // Progress<T> без окна отдавал бы доли вразнобой.
    private sealed class Steps(Action<double> report) : IProgress<double>
    {
        private int _last = -1;

        public void Report(double value)
        {
            if ((int)(value * 100) is var percent && percent == _last)
                return;
            _last = percent;
            report(value);
        }
    }
}
