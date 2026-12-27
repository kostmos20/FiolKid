using ZapretPro.Core.Health;
using ZapretPro.Core.Infrastructure;
using ZapretPro.Core.Vpn;
using ZapretPro.Core.Zapret;

namespace ZapretPro.Core.Tests;

public sealed class WatchdogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "OdnaKnopkaTests", Guid.NewGuid().ToString("N"));
    private readonly FakeZapret _zapret = new("general", "ALT", "ALT2", "ALT3");
    private readonly FakeTelegram _telegram = new();
    private readonly FakeVpn _vpn = new();
    private readonly FakeTime _time = new();
    private readonly FakeProbe _probe;
    private readonly SettingsStore _settings;
    private readonly Watchdog _watchdog;

    public WatchdogTests()
    {
        _probe = new FakeProbe(_zapret, _telegram, _vpn);
        _settings = new SettingsStore(Path.Combine(_dir, "settings.json"));
        _watchdog = new Watchdog(_zapret, _telegram, _vpn, _probe, _settings,
            new WatchdogOptions { WarmUp = TimeSpan.Zero, MinSwitchInterval = TimeSpan.Zero }, _time);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private ZapretState State => _watchdog.Status.State;

    [Fact]
    public async Task Startup_without_saved_strategy_picks_first_working_and_remembers_it()
    {
        _zapret.Works("ALT2");

        await _watchdog.StartAsync(default);

        Assert.Equal(ZapretState.Working, State);
        Assert.Equal("ALT2", _zapret.Current);
        Assert.Equal(["general", "ALT", "ALT2"], _zapret.Started);
        Assert.Equal("ALT2", _settings.Load().LastStrategyId);
    }

    [Fact]
    public async Task Startup_uses_saved_strategy_first()
    {
        _zapret.Works("ALT", "ALT3");
        _settings.Update(s => s.LastStrategyId = "ALT3");

        await _watchdog.StartAsync(default);

        Assert.Equal(["ALT3"], _zapret.Started);
        Assert.Equal(ZapretState.Working, State);
    }

    [Fact]
    public async Task Saved_strategy_that_stopped_working_is_replaced_searching_around_the_circle()
    {
        _zapret.Works("ALT");
        _settings.Update(s => s.LastStrategyId = "ALT2");

        await _watchdog.StartAsync(default);

        Assert.Equal(["ALT2", "ALT3", "general", "ALT"], _zapret.Started);
        Assert.Equal("ALT", _settings.Load().LastStrategyId);
    }

    [Fact]
    public async Task Manual_strategy_is_used_alone_and_missing_services_go_through_vpn()
    {
        _zapret.Works("ALT", youtube: true, discord: false);
        _zapret.Works("ALT3");
        _settings.Update(s =>
        {
            s.StrategyMode = StrategyModes.Manual;
            s.ManualStrategyId = "ALT";
        });

        await _watchdog.StartAsync(default);

        Assert.Equal(["ALT"], _zapret.Started);
        Assert.Equal(ZapretState.Partial, State);
        Assert.Contains(Service.Discord, _watchdog.Status.ViaVpn);

        // И при проверках не уходит на другой альт, хотя ALT3 открыл бы всё
        _zapret.Breaks("ALT");
        await _watchdog.CheckAsync(default);
        await _watchdog.CheckAsync(default);
        Assert.DoesNotContain("ALT3", _zapret.Started);
    }

    [Fact]
    public async Task Fastest_mode_measures_every_strategy_and_keeps_the_quickest_working_one()
    {
        var speed = new FakeSpeed(_zapret) { ["general"] = (4, 9000), ["ALT"] = (2, 1000), ["ALT2"] = (4, 2500), ["ALT3"] = (4, 4000) };
        var watchdog = new Watchdog(_zapret, _telegram, _vpn, _probe, _settings,
            new WatchdogOptions { WarmUp = TimeSpan.Zero, MinSwitchInterval = TimeSpan.Zero }, _time, speed);
        _zapret.Works("general", "ALT2", "ALT3");
        _zapret.Works("ALT", youtube: true, discord: false);
        _settings.Update(s => s.StrategyMode = StrategyModes.Fastest);

        await watchdog.StartAsync(default);

        // Отсев всех по порядку, затем точный замер трёх лучших (ALT2, ALT3, general) и запуск победителя
        Assert.Equal(["general", "ALT", "ALT2", "ALT3", "ALT2", "ALT3", "general", "ALT2"], _zapret.Started);
        Assert.Equal("ALT2", _zapret.Current);
        Assert.Equal(ZapretState.Working, watchdog.Status.State);
        var saved = _settings.Load();
        Assert.Equal("ALT2", saved.LastStrategyId);
        Assert.Equal(4, saved.StrategyBenchmark!.Count);

        // Свежий замер не повторяется при следующем запуске
        await watchdog.StopAsync(default);
        _zapret.Started.Clear();
        await watchdog.StartAsync(default);
        Assert.Equal(["ALT2"], _zapret.Started);
    }

    [Fact]
    public async Task Fastest_mode_stops_screening_once_enough_fast_strategies_are_found()
    {
        var speed = new FakeSpeed(_zapret) { ["general"] = (4, 500), ["ALT"] = (4, 600), ["ALT2"] = (4, 700), ["ALT3"] = (4, 100) };
        var watchdog = new Watchdog(_zapret, _telegram, _vpn, _probe, _settings,
            new WatchdogOptions { WarmUp = TimeSpan.Zero, ScreenWarmUp = TimeSpan.Zero, MinSwitchInterval = TimeSpan.Zero }, _time, speed);
        _zapret.Works("general", "ALT", "ALT2", "ALT3");
        _settings.Update(s => s.StrategyMode = StrategyModes.Fastest);

        await watchdog.StartAsync(default);

        // Три быстрых нашлись сразу — ALT3 не проверяли вовсе
        Assert.DoesNotContain("ALT3", _zapret.Started);
        Assert.Equal("general", _zapret.Current);
        Assert.Equal(-2, _settings.Load().StrategyBenchmark!.Single(b => b.Id == "ALT3").Milliseconds);
    }

    [Fact]
    public async Task Measure_all_button_checks_every_alt_without_stopping_early()
    {
        var speed = new FakeSpeed(_zapret) { ["general"] = (4, 500), ["ALT"] = (4, 600), ["ALT2"] = (4, 700), ["ALT3"] = (4, 100) };
        var watchdog = new Watchdog(_zapret, _telegram, _vpn, _probe, _settings,
            new WatchdogOptions { WarmUp = TimeSpan.Zero, ScreenWarmUp = TimeSpan.Zero, MinSwitchInterval = TimeSpan.Zero }, _time, speed);
        _zapret.Works("general", "ALT", "ALT2", "ALT3");
        _settings.Update(s => s.StrategyMode = StrategyModes.Fastest);
        await watchdog.StartAsync(default);
        Assert.DoesNotContain("ALT3", _zapret.Started);

        await watchdog.BenchmarkAsync(default, all: true);

        // Проверены все, и самый быстрый оказался последним
        Assert.Contains("ALT3", _zapret.Started);
        Assert.All(_settings.Load().StrategyBenchmark!, b => Assert.True(b.Milliseconds >= 0, b.Id));
        Assert.Equal("ALT3", _zapret.Current);
    }

    [Fact]
    public async Task Measuring_in_manual_mode_keeps_the_chosen_alt()
    {
        var speed = new FakeSpeed(_zapret) { ["general"] = (4, 500), ["ALT"] = (4, 600), ["ALT2"] = (4, 700), ["ALT3"] = (4, 100) };
        var watchdog = new Watchdog(_zapret, _telegram, _vpn, _probe, _settings,
            new WatchdogOptions { WarmUp = TimeSpan.Zero, ScreenWarmUp = TimeSpan.Zero, MinSwitchInterval = TimeSpan.Zero }, _time, speed);
        _zapret.Works("general", "ALT", "ALT2", "ALT3");
        _settings.Update(s =>
        {
            s.StrategyMode = StrategyModes.Manual;
            s.ManualStrategyId = "ALT";
        });
        await watchdog.StartAsync(default);

        await watchdog.BenchmarkAsync(default, all: true);

        Assert.Equal("ALT", _zapret.Current);
        Assert.Equal(4, _settings.Load().StrategyBenchmark!.Count);
    }

    [Fact]
    public async Task Fastest_mode_screens_previous_winner_first()
    {
        var speed = new FakeSpeed(_zapret) { ["general"] = (0, 9000), ["ALT"] = (0, 9000), ["ALT2"] = (0, 9000), ["ALT3"] = (4, 300) };
        var watchdog = new Watchdog(_zapret, _telegram, _vpn, _probe, _settings,
            new WatchdogOptions { WarmUp = TimeSpan.Zero, ScreenWarmUp = TimeSpan.Zero, MinSwitchInterval = TimeSpan.Zero }, _time, speed);
        _zapret.Works("ALT3");
        _settings.Update(s =>
        {
            s.StrategyMode = StrategyModes.Fastest;
            s.LastStrategyId = "ALT3";
        });

        await watchdog.StartAsync(default);

        Assert.Equal("ALT3", _zapret.Started[0]);
        Assert.Equal("ALT3", _zapret.Current);
    }

    [Fact]
    public async Task Startup_starts_telegram_proxy()
    {
        _zapret.Works("general");

        await _watchdog.StartAsync(default);

        Assert.True(_telegram.IsRunning);
        Assert.True(_watchdog.Status.TelegramRunning);
    }

    private sealed class FakeActivity : IActivityMonitor
    {
        public string? Busy { get; set; }
        public string? BusyReason() => Busy;
    }

    /// <summary>Сторож со спокойными настройками по умолчанию (пауза 15 минут) и подменой «компьютер занят».</summary>
    private (Watchdog Watchdog, FakeActivity Activity, List<string> Log) Calm()
    {
        var activity = new FakeActivity();
        var watchdog = new Watchdog(_zapret, _telegram, _vpn, _probe, _settings,
            new WatchdogOptions { WarmUp = TimeSpan.Zero }, _time, activity: activity);
        var log = new List<string>();
        watchdog.Log += log.Add;
        return (watchdog, activity, log);
    }

    [Fact]
    public async Task Strategy_is_not_switched_again_within_15_minutes()
    {
        _zapret.Works("general", "ALT2");
        var (watchdog, _, log) = Calm();
        await watchdog.StartAsync(default);
        _zapret.Started.Clear();

        _time.Advance(TimeSpan.FromMinutes(5));
        _zapret.Breaks("general");
        await watchdog.CheckAsync(default);
        await watchdog.CheckAsync(default);

        // Рано: winws не трогаем, YouTube и Discord пока через VPN
        Assert.Empty(_zapret.Started);
        Assert.Equal(ZapretState.Partial, watchdog.Status.State);
        Assert.Contains(Service.YouTube, watchdog.Status.ViaVpn);
        Assert.Contains(log, l => l.Contains("Альт не меняю"));

        // Ещё рано — и в журнале не повторяемся
        var lines = log.Count;
        await watchdog.CheckAsync(default);
        Assert.Empty(_zapret.Started);
        Assert.Equal(lines, log.Count);

        // Прошло 15 минут с перебора — подбираем
        _time.Advance(TimeSpan.FromMinutes(10));
        await watchdog.CheckAsync(default);
        Assert.Equal(["ALT", "ALT2"], _zapret.Started);
        Assert.Equal(ZapretState.Working, watchdog.Status.State);
        Assert.DoesNotContain(Service.YouTube, watchdog.Status.ViaVpn);
    }

    [Fact]
    public async Task No_search_while_a_game_is_running()
    {
        _zapret.Works("general", "ALT2");
        var (watchdog, activity, log) = Calm();
        await watchdog.StartAsync(default);
        _zapret.Started.Clear();

        _time.Advance(TimeSpan.FromHours(1));
        activity.Busy = "идёт игра (dota2.exe)";
        _zapret.Breaks("general");
        await watchdog.CheckAsync(default);
        await watchdog.CheckAsync(default);
        _time.Advance(TimeSpan.FromHours(2));
        await watchdog.CheckAsync(default);

        Assert.Empty(_zapret.Started);
        Assert.Contains(log, l => l.Contains("dota2.exe"));

        // Игру закрыли — подбор при следующей проверке
        activity.Busy = null;
        await watchdog.CheckAsync(default);
        Assert.Equal(["ALT", "ALT2"], _zapret.Started);
        Assert.Equal(ZapretState.Working, watchdog.Status.State);
    }

    [Fact]
    public async Task Check_button_searches_even_during_a_game()
    {
        _zapret.Works("general", "ALT2");
        var (watchdog, activity, _) = Calm();
        await watchdog.StartAsync(default);
        _zapret.Started.Clear();
        activity.Busy = "идёт игра (dota2.exe)";
        _zapret.Breaks("general");
        await watchdog.CheckAsync(default);
        await watchdog.CheckAsync(default);
        Assert.Empty(_zapret.Started);

        await watchdog.CheckAsync(default, manual: true);

        Assert.Equal(["ALT", "ALT2"], _zapret.Started);
    }

    [Fact]
    public async Task Hourly_retry_waits_while_computer_is_busy()
    {
        var (watchdog, activity, _) = Calm();
        await watchdog.StartAsync(default);
        Assert.Equal(ZapretState.Failed, watchdog.Status.State);
        _zapret.Started.Clear();
        _zapret.Works("ALT3");

        activity.Busy = "открыто полноэкранное приложение";
        _time.Advance(TimeSpan.FromHours(3));
        await watchdog.CheckAsync(default);
        Assert.Empty(_zapret.Started);
        Assert.Equal(ZapretState.Failed, watchdog.Status.State);

        activity.Busy = null;
        await watchdog.CheckAsync(default);
        Assert.Equal(ZapretState.Working, watchdog.Status.State);
    }

    [Fact]
    public async Task Startup_speed_benchmark_waits_for_idle()
    {
        var speed = new FakeSpeed(_zapret) { ["general"] = (4, 9000), ["ALT"] = (4, 1000), ["ALT2"] = (4, 2500), ["ALT3"] = (4, 4000) };
        _zapret.Works("general", "ALT", "ALT2", "ALT3");
        _settings.Update(s => s.StrategyMode = StrategyModes.Fastest);
        var activity = new FakeActivity { Busy = "идёт игра (VRChat.exe)" };
        var watchdog = new Watchdog(_zapret, _telegram, _vpn, _probe, _settings,
            new WatchdogOptions { WarmUp = TimeSpan.Zero, ScreenWarmUp = TimeSpan.Zero }, _time, speed, activity);

        await watchdog.StartAsync(default);

        // Замера не было — запущен первый рабочий альт, без двадцати перезапусков
        Assert.Equal(["general"], _zapret.Started);
        Assert.Null(_settings.Load().StrategyBenchmarkAt);
    }

    [Fact]
    public async Task Single_failed_check_does_not_switch_but_two_in_a_row_do()
    {
        _zapret.Works("general", "ALT2");
        await _watchdog.StartAsync(default);
        _zapret.Started.Clear();

        _zapret.Breaks("general");
        await _watchdog.CheckAsync(default);
        Assert.Empty(_zapret.Started);
        Assert.Equal("general", _zapret.Current);

        await _watchdog.CheckAsync(default);
        Assert.Equal(["ALT", "ALT2"], _zapret.Started);
        Assert.Equal(ZapretState.Working, State);
        Assert.Equal("ALT2", _settings.Load().LastStrategyId);
    }

    [Fact]
    public async Task Successful_check_resets_failure_counter()
    {
        _zapret.Works("general", "ALT");
        await _watchdog.StartAsync(default);
        _zapret.Started.Clear();

        _probe.FailNext = 1;
        await _watchdog.CheckAsync(default);
        await _watchdog.CheckAsync(default);
        _probe.FailNext = 1;
        await _watchdog.CheckAsync(default);

        Assert.Empty(_zapret.Started);
        Assert.Equal(ZapretState.Working, State);
    }

    [Fact]
    public async Task When_nothing_helps_zapret_stops_and_retries_only_after_an_hour()
    {
        await _watchdog.StartAsync(default);

        Assert.Equal(ZapretState.Failed, State);
        Assert.False(_zapret.IsRunning);
        Assert.Equal(4, _zapret.Started.Count);
        Assert.Null(_settings.Load().LastStrategyId);

        _zapret.Started.Clear();
        _zapret.Works("ALT3");
        _time.Advance(TimeSpan.FromMinutes(59));
        await _watchdog.CheckAsync(default);
        Assert.Empty(_zapret.Started);
        Assert.Equal(ZapretState.Failed, State);

        _time.Advance(TimeSpan.FromMinutes(1));
        await _watchdog.CheckAsync(default);
        Assert.Equal(ZapretState.Working, State);
        Assert.Equal("ALT3", _zapret.Current);
    }

    [Fact]
    public async Task Partial_success_keeps_best_strategy_without_flapping()
    {
        _zapret.Works("ALT2", discord: false);
        _zapret.Works("ALT3", youtube: false, discord: false);

        await _watchdog.StartAsync(default);

        Assert.Equal(ZapretState.Partial, State);
        Assert.Equal("ALT2", _zapret.Current);

        _zapret.Started.Clear();
        for (var i = 0; i < 5; i++)
            await _watchdog.CheckAsync(default);
        Assert.Empty(_zapret.Started);
        Assert.Equal(ZapretState.Partial, State);
    }

    [Fact]
    public async Task Partial_mode_searches_again_when_even_the_working_part_breaks()
    {
        _zapret.Works("ALT2", discord: false);
        _zapret.Works("general", youtube: false, discord: false);
        await _watchdog.StartAsync(default);
        _zapret.Works("ALT3");
        _zapret.Breaks("ALT2");

        await _watchdog.CheckAsync(default);
        await _watchdog.CheckAsync(default);

        Assert.Equal(ZapretState.Working, State);
        Assert.Equal("ALT3", _zapret.Current);
    }

    [Fact]
    public async Task Partial_mode_retries_full_search_after_an_hour()
    {
        _zapret.Works("ALT2", discord: false);
        await _watchdog.StartAsync(default);
        _zapret.Works("general");

        _time.Advance(TimeSpan.FromHours(1));
        await _watchdog.CheckAsync(default);

        Assert.Equal(ZapretState.Working, State);
        Assert.Equal("general", _zapret.Current);
    }

    [Fact]
    public async Task No_internet_stops_search_and_keeps_strategy()
    {
        _probe.Internet = false;

        await _watchdog.StartAsync(default);

        Assert.Equal(ZapretState.NoInternet, State);
        // Проверили без winws (вдруг интернет ломает сам альт) и запустили его обратно
        Assert.Equal(["general", "general"], _zapret.Started);
        Assert.Equal("general", _zapret.Current);

        _zapret.Started.Clear();
        await _watchdog.CheckAsync(default);
        await _watchdog.CheckAsync(default);
        Assert.Empty(_zapret.Started);
    }

    [Fact]
    public async Task Removed_youtube_ws_alt_is_moved_to_2_0_general_without_error()
    {
        var zapret = new FakeZapret("general", "2.0 general", "2.0 ALT");
        zapret.Works("2.0 general");
        _settings.Update(s =>
        {
            s.StrategyMode = StrategyModes.Manual;
            s.ManualStrategyId = "2.0 YouTube WS";
            s.LastStrategyId = "2.0 YouTube WS2";
        });
        var watchdog = new Watchdog(zapret, _telegram, _vpn, new FakeProbe(zapret, _telegram, _vpn), _settings,
            new WatchdogOptions { WarmUp = TimeSpan.Zero, MinSwitchInterval = TimeSpan.Zero }, _time);

        await watchdog.StartAsync(default);

        Assert.Equal(["2.0 general"], zapret.Started);
        Assert.Equal(ZapretState.Working, watchdog.Status.State);
        Assert.Equal("2.0 general", _settings.Load().ManualStrategyId);
        Assert.Equal("2.0 general", _settings.Load().LastStrategyId);
    }

    [Fact]
    public async Task Alt_that_breaks_all_internet_is_skipped()
    {
        _zapret.Works("ALT", "ALT2");
        _probe.BreaksInternet.Add("ALT");

        await _watchdog.StartAsync(default);

        Assert.Equal(ZapretState.Working, State);
        Assert.Equal("ALT2", _zapret.Current);
    }

    [Fact]
    public async Task Working_alt_that_starts_breaking_internet_is_replaced()
    {
        _zapret.Works("general", "ALT");
        await _watchdog.StartAsync(default);
        Assert.Equal("general", _zapret.Current);

        _probe.BreaksInternet.Add("general");
        await _watchdog.CheckAsync(default);

        Assert.Equal("ALT", _zapret.Current);
        Assert.Equal(ZapretState.Working, State);
    }

    [Fact]
    public async Task Search_keeps_vpn_fallback_until_a_working_alt_is_found()
    {
        await _watchdog.StartAsync(default);
        Assert.Equal(ZapretState.Failed, State);
        Assert.True(_vpn.Carries(RouteSet.YouTube));

        _zapret.Works("ALT3");
        _time.Advance(TimeSpan.FromHours(1.5));
        var appliedBefore = _vpn.Applied.Count;
        await _watchdog.CheckAsync(default);

        Assert.Equal(ZapretState.Working, State);
        Assert.Equal("ALT3", _zapret.Current);
        // Пока шёл перебор, YouTube не терял VPN: снят только в самом конце, когда нашёлся альт
        var during = _vpn.Applied.Skip(appliedBefore).ToList();
        Assert.All(during.Take(during.Count - 1), set => Assert.Contains(RouteSet.YouTube, set));
        Assert.DoesNotContain(RouteSet.YouTube, _vpn.Routes);
    }

    [Fact]
    public async Task Broken_driver_of_one_engine_moves_search_to_the_other_engine()
    {
        var zapret = new FakeZapret("general", "ALT", "2.0 general", "2.0 ALT");
        zapret.UseEngine2("2.0 general", "2.0 ALT");
        zapret.BreakDriverOf1 = true;
        zapret.Works("2.0 ALT");
        var watchdog = new Watchdog(zapret, _telegram, _vpn, new FakeProbe(zapret, _telegram, _vpn), _settings,
            new WatchdogOptions { WarmUp = TimeSpan.Zero, MinSwitchInterval = TimeSpan.Zero }, _time);

        await watchdog.StartAsync(default);

        Assert.Equal(ZapretState.Working, watchdog.Status.State);
        Assert.Equal("2.0 ALT", zapret.Current);
        Assert.Equal(["general", "2.0 general", "2.0 ALT"], zapret.Started);
        Assert.False(watchdog.Status.NeedsReboot);
    }

    [Fact]
    public async Task Finalist_that_opens_nothing_on_full_measure_cannot_win()
    {
        // Отсев смотрит заголовки: general и ALT «быстрые», но на полной загрузке general не открыл ничего
        var speed = new FakeSpeed(_zapret) { ["general"] = (0, 48000), ["ALT"] = (4, 1500), ["ALT2"] = (4, 2500), ["ALT3"] = (4, 3500) };
        speed.Quick["general"] = (4, 300);
        speed.Quick["ALT"] = (4, 500);
        var watchdog = new Watchdog(_zapret, _telegram, _vpn, _probe, _settings,
            new WatchdogOptions { WarmUp = TimeSpan.Zero, MinSwitchInterval = TimeSpan.Zero }, _time, speed);
        _zapret.Works("ALT", "ALT2", "ALT3");
        _settings.Update(s => s.StrategyMode = StrategyModes.Fastest);

        await watchdog.StartAsync(default);

        Assert.Equal("ALT", _zapret.Current);
        Assert.Equal("ALT", _settings.Load().LastStrategyId);
        Assert.Equal(ZapretState.Working, watchdog.Status.State);
    }

    [Fact]
    public async Task After_internet_returns_working_strategy_is_kept()
    {
        _probe.Internet = false;
        _zapret.Works("general");
        await _watchdog.StartAsync(default);

        _probe.Internet = true;
        await _watchdog.CheckAsync(default);

        Assert.Equal(ZapretState.Working, State);
        Assert.Equal("general", _settings.Load().LastStrategyId);
    }

    [Fact]
    public async Task After_internet_returns_broken_strategy_is_replaced()
    {
        _probe.Internet = false;
        _zapret.Works("ALT");
        await _watchdog.StartAsync(default);

        _probe.Internet = true;
        await _watchdog.CheckAsync(default);
        await _watchdog.CheckAsync(default);

        Assert.Equal(ZapretState.Working, State);
        Assert.Equal("ALT", _zapret.Current);
    }

    [Fact]
    public async Task Crashed_winws_is_restarted_with_same_strategy()
    {
        _zapret.Works("ALT");
        await _watchdog.StartAsync(default);
        _zapret.Started.Clear();

        _zapret.Crash();
        await _watchdog.CheckAsync(default);

        Assert.Equal(["ALT"], _zapret.Started);
        Assert.True(_zapret.IsRunning);
        Assert.Equal(ZapretState.Working, State);
    }

    [Fact]
    public async Task Parts_switched_off_by_toggles_are_stopped_and_not_checked()
    {
        // Включён только Telegram (тумблер при выключенной программе)
        var parts = WatchdogParts.Telegram;
        _watchdog.Parts = () => parts;
        _zapret.Works("general");

        await _watchdog.StartAsync(default);

        Assert.Empty(_zapret.Started);
        Assert.True(_telegram.IsRunning);
        Assert.Equal(ZapretState.Stopped, State);

        // Включили YouTube и Discord на ходу — zapret запускается сразу
        parts |= WatchdogParts.Zapret;
        await _watchdog.ApplyPartsAsync(default);
        Assert.Equal(["general"], _zapret.Started);
        Assert.Equal(ZapretState.Working, State);

        // Выключили Telegram — прокси останавливается, проверка его не поднимает
        parts &= ~WatchdogParts.Telegram;
        await _watchdog.ApplyPartsAsync(default);
        await _watchdog.CheckAsync(default);
        Assert.False(_telegram.IsRunning);
        Assert.True(_zapret.IsRunning);
        Assert.Equal(1, _telegram.Starts);
    }

    [Fact]
    public async Task Crashed_telegram_proxy_is_restarted_on_check()
    {
        _zapret.Works("general");
        await _watchdog.StartAsync(default);

        _telegram.Crash();
        await _watchdog.CheckAsync(default);

        Assert.True(_telegram.IsRunning);
        Assert.Equal(2, _telegram.Starts);
    }

    [Fact]
    public async Task Strategies_that_fail_to_start_are_skipped()
    {
        _zapret.FailToStart("general", "ALT");
        _zapret.Works("ALT2");

        await _watchdog.StartAsync(default);

        Assert.Equal("ALT2", _zapret.Current);
        Assert.Null(_watchdog.Status.LastError);
    }

    [Fact]
    public async Task Zapret_that_never_starts_is_reported()
    {
        _zapret.FailToStart("general", "ALT", "ALT2", "ALT3");

        await _watchdog.StartAsync(default);

        Assert.Equal(ZapretState.Failed, State);
        Assert.Contains("не запускается", _watchdog.Status.LastError);
    }

    [Fact]
    public async Task Broken_driver_stops_search_at_once_and_says_reboot()
    {
        _zapret.BreakDriver = true;

        await _watchdog.StartAsync(default);

        Assert.Single(_zapret.Started);                 // а не все стратегии подряд
        Assert.Equal(ZapretState.Failed, State);
        Assert.Contains("Перезагрузи компьютер", _watchdog.Status.LastError);
        Assert.True(_watchdog.Status.NeedsReboot);
        Assert.Equal(new HashSet<RouteSet> { RouteSet.YouTube, RouteSet.Discord }, _vpn.Routes); // запасной канал всё равно включён
    }

    [Fact]
    public async Task Stop_stops_everything()
    {
        _zapret.Works("general");
        await _watchdog.StartAsync(default);

        await _watchdog.StopAsync(default);

        Assert.False(_zapret.IsRunning);
        Assert.False(_telegram.IsRunning);
        Assert.True(_vpn.Stopped);
        Assert.Equal(ZapretState.Stopped, State);
        Assert.Null(_watchdog.Status.StrategyId);
    }

    [Fact]
    public async Task Working_zapret_keeps_only_ai_in_vpn()
    {
        _zapret.Works("general");

        await _watchdog.StartAsync(default);

        Assert.Empty(_vpn.Routes);
        Assert.Equal([Service.Ai], _watchdog.Status.ViaVpn);
        Assert.True(_watchdog.Status.LastReport![Service.Ai]);
    }

    [Fact]
    public async Task When_zapret_fails_youtube_and_discord_go_through_vpn()
    {
        await _watchdog.StartAsync(default);

        Assert.Equal(ZapretState.Failed, State);
        Assert.Equal(new HashSet<RouteSet> { RouteSet.YouTube, RouteSet.Discord }, _vpn.Routes);
        Assert.Contains(Service.YouTube, _watchdog.Status.ViaVpn);
        Assert.True(_watchdog.Status.LastReport![Service.YouTube]);
        Assert.True(_watchdog.Status.LastReport[Service.Discord]);
    }

    [Fact]
    public async Task Partial_mode_sends_only_the_missing_service_through_vpn()
    {
        _zapret.Works("ALT", discord: false);

        await _watchdog.StartAsync(default);

        Assert.Equal(ZapretState.Partial, State);
        Assert.Equal(new HashSet<RouteSet> { RouteSet.Discord }, _vpn.Routes);
    }

    [Fact]
    public async Task Hourly_retry_does_not_mistake_vpn_for_a_working_strategy()
    {
        await _watchdog.StartAsync(default);
        _probe.Clear();

        _time.Advance(TimeSpan.FromHours(1));
        await _watchdog.CheckAsync(default);

        // YouTube и Discord всё это время шли через VPN, но альты проверялись напрямую, мимо туннеля, —
        // поэтому ни один не «сработал»
        Assert.Contains(_probe.Direct, d => d.SetEquals([Service.YouTube, Service.Discord]));
        Assert.Equal(ZapretState.Failed, State);
        Assert.Null(_settings.Load().LastStrategyId);
        Assert.Equal(new HashSet<RouteSet> { RouteSet.YouTube, RouteSet.Discord }, _vpn.Routes);
    }

    // ---------- Части не ждут друг друга ----------

    [Fact]
    public async Task Zapret_and_telegram_do_not_wait_for_a_hanging_vpn()
    {
        _zapret.Works("general");
        _vpn.Hang = new TaskCompletionSource();

        var start = _watchdog.StartAsync(default);

        // VPN ещё подключается, а альт уже подобран и прокси Telegram работает
        Assert.False(start.IsCompleted);
        Assert.Equal(ZapretState.Working, State);
        Assert.True(_telegram.IsRunning);

        _vpn.Hang.SetResult();
        await start;
        Assert.Equal(VpnState.Connected, _watchdog.Status.Vpn.State);
    }

    [Fact]
    public async Task Crashing_zapret_does_not_stop_telegram_or_vpn()
    {
        _zapret.Throws = true;
        var log = new List<string>();
        _watchdog.Log += log.Add;

        await _watchdog.StartAsync(default);
        await _watchdog.CheckAsync(default);

        Assert.Contains(log, l => l.StartsWith("zapret: ошибка"));
        Assert.True(_telegram.IsRunning);
        Assert.Equal(VpnState.Connected, _watchdog.Status.Vpn.State);
        Assert.True(_watchdog.Status.LastReport![Service.Ai]);
    }

    [Fact]
    public async Task Telegram_proxy_that_does_not_start_does_not_stop_zapret_or_vpn()
    {
        _zapret.Works("general");
        _telegram.FailToStart = true;

        await _watchdog.StartAsync(default);

        Assert.False(_telegram.IsRunning);
        Assert.Equal(ZapretState.Working, State);
        Assert.Equal(VpnState.Connected, _watchdog.Status.Vpn.State);
    }

    [Fact]
    public async Task Dead_vpn_does_not_look_like_no_internet_to_zapret()
    {
        _zapret.Works("general");
        _vpn.Result = VpnState.ServerNotResponding;

        await _watchdog.StartAsync(default);
        await _watchdog.CheckAsync(default);
        await _watchdog.CheckAsync(default);

        Assert.Equal(ZapretState.Working, State);
        Assert.Equal(["general"], _zapret.Started);
        Assert.True(_watchdog.Status.LastReport!.InternetOk);
    }

    [Fact]
    public async Task Dead_vpn_is_retried_with_growing_pauses()
    {
        _zapret.Works("general");
        _vpn.Result = VpnState.Failed;
        await _watchdog.StartAsync(default);
        Assert.Single(_vpn.Applied);

        // Сразу — рано, через 15 с — пробуем; следующая пауза уже 30 с
        await _watchdog.CheckAsync(default);
        Assert.Single(_vpn.Applied);
        _time.Advance(TimeSpan.FromSeconds(15));
        await _watchdog.CheckAsync(default);
        Assert.Equal(2, _vpn.Applied.Count);
        _time.Advance(TimeSpan.FromSeconds(15));
        await _watchdog.CheckAsync(default);
        Assert.Equal(2, _vpn.Applied.Count);
        _time.Advance(TimeSpan.FromSeconds(15));
        await _watchdog.CheckAsync(default);
        Assert.Equal(3, _vpn.Applied.Count);

        // Поднялся — паузы сбрасываются
        _vpn.Result = VpnState.Connected;
        _time.Advance(TimeSpan.FromMinutes(1));
        await _watchdog.CheckAsync(default);
        await _watchdog.CheckAsync(default);
        Assert.Equal(5, _vpn.Applied.Count);
    }

    [Fact]
    public async Task Telegram_fallback_needs_a_live_vpn_and_is_dropped_when_vpn_dies()
    {
        _zapret.Works("general");
        await _watchdog.StartAsync(default);
        _probe.TelegramUpstream = false;
        await _watchdog.CheckAsync(default);
        await _watchdog.CheckAsync(default);
        Assert.Contains(RouteSet.Telegram, _vpn.Routes);

        // VPN умер — Telegram не держим в мёртвом туннеле
        _vpn.Result = VpnState.ServerNotResponding;
        await _watchdog.CheckAsync(default);
        Assert.DoesNotContain(RouteSet.Telegram, _vpn.Routes);
        Assert.DoesNotContain(Service.Telegram, _watchdog.Status.ViaVpn);

        // И пока VPN мёртв, снова не включаем
        _time.Advance(TimeSpan.FromMinutes(10));
        await _watchdog.CheckAsync(default);
        _time.Advance(TimeSpan.FromMinutes(10));
        await _watchdog.CheckAsync(default);
        Assert.DoesNotContain(Service.Telegram, _watchdog.Status.ViaVpn);
    }

    [Fact]
    public async Task Telegram_goes_through_vpn_after_two_failures_and_retries_after_an_hour()
    {
        _zapret.Works("general");
        await _watchdog.StartAsync(default);

        _probe.TelegramUpstream = false;
        await _watchdog.CheckAsync(default);
        Assert.DoesNotContain(RouteSet.Telegram, _vpn.Routes);

        await _watchdog.CheckAsync(default);
        Assert.Contains(RouteSet.Telegram, _vpn.Routes);
        Assert.Contains(Service.Telegram, _watchdog.Status.ViaVpn);

        // Через VPN Telegram работает — пока не прошёл час, запасной канал не снимаем
        await _watchdog.CheckAsync(default);
        Assert.Contains(RouteSet.Telegram, _vpn.Routes);

        _probe.TelegramUpstream = true;
        _time.Advance(TimeSpan.FromHours(1));
        await _watchdog.CheckAsync(default);
        Assert.DoesNotContain(RouteSet.Telegram, _vpn.Routes);

        await _watchdog.CheckAsync(default);
        Assert.DoesNotContain(RouteSet.Telegram, _vpn.Routes);
    }

    [Fact]
    public async Task Without_key_service_left_for_vpn_is_still_checked_and_not_stuck_on_checking()
    {
        _vpn.HasKey = false;
        _zapret.Works("general", youtube: false, discord: true);
        _settings.Update(s =>
        {
            s.StrategyMode = StrategyModes.Manual;
            s.ManualStrategyId = "general";
        });

        await _watchdog.StartAsync(default);

        var report = _watchdog.Status.LastReport!;
        Assert.True(report.Services.ContainsKey(Service.YouTube));
        Assert.False(report[Service.YouTube]);
        Assert.True(report[Service.Discord]);
    }

    [Fact]
    public async Task Failed_telegram_retry_goes_back_to_vpn_at_once_and_next_tries_are_rarer()
    {
        _zapret.Works("general");
        await _watchdog.StartAsync(default);
        _probe.TelegramUpstream = false;
        await _watchdog.CheckAsync(default);
        await _watchdog.CheckAsync(default);
        Assert.Contains(RouteSet.Telegram, _vpn.Routes);

        // Через час проба без VPN: провалилась — обратно на VPN с первой же проверки
        _time.Advance(TimeSpan.FromHours(1));
        await _watchdog.CheckAsync(default);
        Assert.DoesNotContain(RouteSet.Telegram, _vpn.Routes);
        await _watchdog.CheckAsync(default);
        Assert.Contains(RouteSet.Telegram, _vpn.Routes);

        // Следующая проба уже не через час, а через три
        _time.Advance(TimeSpan.FromHours(2));
        await _watchdog.CheckAsync(default);
        Assert.Contains(RouteSet.Telegram, _vpn.Routes);
        _time.Advance(TimeSpan.FromHours(1));
        await _watchdog.CheckAsync(default);
        Assert.DoesNotContain(RouteSet.Telegram, _vpn.Routes);
    }

    [Fact]
    public async Task Restart_button_keeps_telegram_on_vpn()
    {
        _zapret.Works("general");
        await _watchdog.StartAsync(default);
        _probe.TelegramUpstream = false;
        await _watchdog.CheckAsync(default);
        await _watchdog.CheckAsync(default);

        await _watchdog.RestartTelegramAsync(default);

        Assert.Contains(Service.Telegram, _watchdog.Status.ViaVpn);
        Assert.Contains(RouteSet.Telegram, _vpn.Routes);
        Assert.True(_watchdog.Status.LastReport![Service.Telegram]);
    }

    [Fact]
    public async Task Youtube_and_discord_from_different_alts_are_glued_together()
    {
        _zapret.MakeCombinable();
        _zapret.Works("ALT", youtube: true, discord: false);
        _zapret.Works("ALT2", youtube: false, discord: true);
        _zapret.Works("ALT + ALT2");

        await _watchdog.StartAsync(default);

        Assert.Equal(ZapretState.Working, State);
        Assert.Equal("ALT + ALT2", _zapret.Current);
        Assert.Equal("ALT + ALT2", _watchdog.Status.StrategyId);
        Assert.DoesNotContain(Service.YouTube, _watchdog.Status.ViaVpn);
        Assert.DoesNotContain(Service.Discord, _watchdog.Status.ViaVpn);
        Assert.Equal("ALT + ALT2", _settings.Load().LastStrategyId);
        // YouTube-профиль от ALT, остальное от ALT2
        var glued = _zapret.StartedStrategies.Last().Args;
        Assert.Contains("list-google.txt\" --dpi-desync=ALT ", glued + " ");
        Assert.Contains("list-general.txt\" --dpi-desync=ALT2 ", glued);
    }

    [Fact]
    public async Task Saved_glued_alt_is_rebuilt_after_restart()
    {
        _zapret.MakeCombinable();
        _zapret.Works("ALT + ALT2");
        _settings.Update(s => s.LastStrategyId = "ALT + ALT2");

        await _watchdog.StartAsync(default);

        Assert.Equal(["ALT + ALT2"], _zapret.Started);
        Assert.Equal(ZapretState.Working, State);
    }

    [Fact]
    public async Task Failed_glue_keeps_best_partial_alt_and_vpn_for_the_rest()
    {
        _zapret.MakeCombinable();
        _zapret.Works("ALT", youtube: true, discord: false);
        _zapret.Works("ALT2", youtube: false, discord: true);

        await _watchdog.StartAsync(default);

        Assert.Equal(ZapretState.Partial, State);
        Assert.Contains("ALT + ALT2", _zapret.Started);
        Assert.Equal("ALT", _zapret.Current);
        Assert.Contains(Service.Discord, _watchdog.Status.ViaVpn);
    }

    [Fact]
    public async Task Without_key_ai_is_not_checked()
    {
        _vpn.HasKey = false;
        _zapret.Works("general");

        await _watchdog.StartAsync(default);

        Assert.All(_probe.Requested, r => Assert.DoesNotContain(Service.Ai, r));
        Assert.Equal(VpnState.NoKey, _watchdog.Status.Vpn.State);
    }

    private sealed class FakeZapret : IZapretRunner
    {
        private readonly Dictionary<string, (bool YouTube, bool Discord)> _works = new();
        private readonly HashSet<string> _failToStart = [];

        public FakeZapret(params string[] ids)
        {
            Strategies = ids.Select(id => new Strategy(id, "--fake")).ToList();
        }

        /// <summary>Альты с отдельным профилем YouTube, как у Flowseal, — их можно склеивать.</summary>
        public void MakeCombinable() =>
            Strategies = Strategies.Select(s => new Strategy(s.Id,
                $"--wf-tcp=443 --filter-tcp=443 --hostlist=\"{{lists}}list-general.txt\" --dpi-desync={s.Id} --new " +
                $"--filter-tcp=443 --hostlist=\"{{lists}}list-google.txt\" --dpi-desync={s.Id}")).ToList();

        public IReadOnlyList<Strategy> Strategies { get; private set; }
        public List<Strategy> StartedStrategies { get; } = [];
        public List<string> Started { get; } = [];
        public string? Current { get; private set; }
        public bool IsRunning { get; private set; }
        public string? LastError { get; private set; }

        public void Works(string id, bool youtube = true, bool discord = true) => _works[id] = (youtube, discord);
        public void Works(params string[] ids) => Array.ForEach(ids, id => Works(id));
        public void Breaks(string id) => _works.Remove(id);
        public void FailToStart(params string[] ids) => _failToStart.UnionWith(ids);
        public void Crash() => IsRunning = false;

        /// <summary>winws падает с исключением при запуске.</summary>
        public bool Throws { get; set; }

        public (bool YouTube, bool Discord) Effect =>
            IsRunning && Current is not null && _works.TryGetValue(Current, out var e) ? e : (false, false);

        public Task<bool> StartAsync(Strategy strategy, CancellationToken ct)
        {
            Started.Add(strategy.Id);
            StartedStrategies.Add(strategy);
            if (Throws)
                throw new InvalidOperationException("winws упал");
            DriverBroken = BreakDriver || BreakDriverOf1 && !strategy.IsWinws2;
            if (DriverBroken)
            {
                IsRunning = false;
                LastError = "Не открывается драйвер zapret (WinDivert). Перезагрузи компьютер";
                return Task.FromResult(false);
            }
            if (_failToStart.Contains(strategy.Id))
            {
                IsRunning = false;
                LastError = $"winws упал на {strategy.Id}";
                return Task.FromResult(false);
            }
            Current = strategy.Id;
            IsRunning = true;
            LastError = null;
            return Task.FromResult(true);
        }

        public void Stop()
        {
            IsRunning = false;
            Current = null;
        }

        public bool DriverBroken { get; private set; }
        public bool BreakDriver { get; set; }

        /// <summary>Сломан драйвер только у движка 1.x: альты 2.0 запускаются.</summary>
        public bool BreakDriverOf1 { get; set; }

        public void UseEngine2(params string[] ids) =>
            Strategies = Strategies.Select(s => ids.Contains(s.Id) ? s with { Engine = Strategy.Winws2 } : s).ToList();
    }

    private sealed class FakeTelegram : ITelegramProxy
    {
        public bool IsRunning { get; private set; }
        public string? LastError => null;
        public int Starts { get; private set; }
        public bool FailToStart { get; set; }

        public Task<bool> StartAsync(CancellationToken ct)
        {
            Starts++;
            IsRunning = !FailToStart;
            return Task.FromResult(IsRunning);
        }

        public void Stop() => IsRunning = false;
        public void Crash() => IsRunning = false;
    }

    private sealed class FakeVpn : IVpn
    {
        public bool HasKey { get; set; } = true;
        public VpnStatus Status { get; private set; } = VpnStatus.Initial;
        public IReadOnlySet<RouteSet> Routes { get; private set; } = new HashSet<RouteSet>();
        public List<IReadOnlySet<RouteSet>> Applied { get; } = [];
        public bool Stopped { get; private set; }
        /// <summary>Чем закончится подключение.</summary>
        public VpnState Result { get; set; } = VpnState.Connected;
        /// <summary>Подключение висит, пока не завершат.</summary>
        public TaskCompletionSource? Hang { get; set; }

        public bool Carries(RouteSet set) => HasKey && !Stopped && Result == VpnState.Connected && Routes.Contains(set);

        public async Task<VpnStatus> ApplyAsync(IReadOnlySet<RouteSet> fallback, CancellationToken ct)
        {
            if (Hang is { } hang)
                await hang.Task;
            Stopped = false;
            Routes = new HashSet<RouteSet>(fallback);
            Applied.Add(Routes);
            Status = new VpnStatus(HasKey ? Result : VpnState.NoKey, 1, fallback, Result == VpnState.Connected ? null : "сервер молчит");
            return Status;
        }

        public Task StopAsync(CancellationToken ct)
        {
            Stopped = true;
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Ведёт себя как настоящая проверка: сервис открывается, если его пробивает текущая стратегия
    /// или если он идёт через VPN.
    /// </summary>
    private sealed class FakeProbe(FakeZapret zapret, FakeTelegram telegram, FakeVpn vpn) : IHealthProbe
    {
        public bool Internet { get; set; } = true;

        /// <summary>Альты, с которыми не открывается вообще ничего, даже контрольный сайт.</summary>
        public HashSet<string> BreaksInternet { get; } = [];

        /// <summary>Доходит ли прокси Telegram до серверов Telegram напрямую.</summary>
        public bool TelegramUpstream { get; set; } = true;

        /// <summary>Сколько следующих проверок провалить вне зависимости от стратегии.</summary>
        public int FailNext { get; set; }

        public List<IReadOnlyCollection<Service>> Requested { get; } = [];

        /// <summary>Какие сервисы просили проверить напрямую, мимо туннеля.</summary>
        public List<IReadOnlySet<Service>> Direct { get; } = [];

        public void Clear()
        {
            lock (this)
            {
                Requested.Clear();
                Direct.Clear();
            }
        }

        public Task<HealthReport> CheckAsync(IReadOnlyCollection<Service> services, IReadOnlySet<Service> direct, CancellationToken ct)
        {
            bool fail;
            lock (this)
            {
                Requested.Add(services);
                Direct.Add(direct);
                // «Провалить следующую» касается проверки zapret
                fail = FailNext > 0 && services.Any(s => s is Service.YouTube or Service.Discord);
                if (fail)
                    FailNext--;
            }
            var effect = zapret.Effect;
            var internet = Internet && !(zapret.IsRunning && zapret.Current is { } alt && BreaksInternet.Contains(alt));

            // Напрямую — только то, что пробивает zapret; иначе ещё и то, что идёт через живой VPN
            var results = services.ToDictionary(s => s, s => internet && s switch
            {
                Service.YouTube => !fail && effect.YouTube || !direct.Contains(s) && vpn.Carries(RouteSet.YouTube),
                Service.Discord => !fail && effect.Discord || !direct.Contains(s) && vpn.Carries(RouteSet.Discord),
                Service.Telegram => telegram.IsRunning && (TelegramUpstream || vpn.Carries(RouteSet.Telegram)),
                Service.Ai => vpn.HasKey && !vpn.Stopped && vpn.Result == VpnState.Connected,
                _ => false,
            });
            return Task.FromResult(new HealthReport(results, internet));
        }
    }

    /// <summary>Замер скорости: сколько адресов из 4 открыл альт и за сколько миллисекунд.</summary>
    private sealed class FakeSpeed(FakeZapret zapret) : Dictionary<string, (int Ok, double Ms)>, IZapretSpeedProbe
    {
        /// <summary>Что покажет быстрый отсев, если не то же, что точный замер.</summary>
        public Dictionary<string, (int Ok, double Ms)> Quick { get; } = [];

        public Task<(int Ok, int Total, double Milliseconds)> MeasureZapretAsync(CancellationToken ct) =>
            Task.FromResult(zapret.Current is { } id && TryGetValue(id, out var r) ? (r.Ok, 4, r.Ms) : (0, 4, 48000.0));

        public Task<(int Ok, int Total, double Milliseconds)> QuickCheckZapretAsync(CancellationToken ct) =>
            zapret.Current is { } id && Quick.TryGetValue(id, out var q) ? Task.FromResult((q.Ok, 4, q.Ms)) : MeasureZapretAsync(ct);
    }

    private sealed class FakeTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 10, 21, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
