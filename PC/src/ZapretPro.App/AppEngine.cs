using System.IO;
using System.Text;
using ZapretPro.Core.Dns;
using ZapretPro.Core.Games;
using ZapretPro.Core.Health;
using ZapretPro.Core.Infrastructure;
using ZapretPro.Core.Key;
using ZapretPro.Core.Update;
using ZapretPro.Core.Vpn;
using ZapretPro.Core.Zapret;

namespace ZapretPro.App;

/// <summary>Состояние сервиса так, как его видит пользователь.</summary>
public enum ServiceLook
{
    Off,
    Checking,
    Working,
    NotWorking,
    /// <summary>Telegram: прокси готов, но сам Telegram к нему ещё не подключили.</summary>
    NeedsConnect,
    /// <summary>Telegram: прокси готов, а сам Telegram просто закрыт — это не поломка.</summary>
    AppClosed,
    /// <summary>Нейросети: нужен ключ (или вставленный не подходит).</summary>
    NeedsKey,
}

/// <summary>Что вставляют: ключ Amnezia, ссылку-подписку или «что угодно — разберись сам».</summary>
public enum CredentialKind
{
    Any,
    Amnezia,
    Subscription,
}

/// <summary>
/// «Мотор» программы: zapret, прокси Telegram, VPN и Watchdog. Окна только показывают его состояние
/// и вызывают его методы — их можно закрывать и открывать, работа продолжается.
/// </summary>
public sealed class AppEngine
{
    private const int MaxLogLines = 500;
    private static readonly TimeSpan ListRefreshInterval = TimeSpan.FromHours(6);

    private readonly SettingsStore _settings = new();
    private readonly ZapretManager _zapret = new();
    private readonly VpnController _vpn;
    private readonly Watchdog _watchdog;
    private readonly ListUpdater _lists;
    private readonly FileLog _fileLog = new();
    private readonly List<string> _log = [];
    private CancellationTokenSource? _cts;
    private Task? _run;

    public AppEngine()
    {
        var secret = _settings.Load().TelegramSecret;
        if (secret is null)
        {
            secret = TelegramProxy.NewSecret();
            _settings.Update(s => s.TelegramSecret = secret);
        }
        Telegram = new TelegramProxy(secret);

        var vpnDir = Path.Combine(AppPaths.InstallDir, "vpn");
        var updatedDir = Path.Combine(AppPaths.DataDir, "lists");
        var zapretLists = Path.Combine(AppPaths.ZapretDir, "lists");
        _lists = new ListUpdater(updatedDir);
        // Если программа в прошлый раз упала, не вернув DNS Windows, — вернуть первым делом
        try
        {
            Task.Run(() => DnsHijack.RecoverAsync(VpnManager.TunnelName, Write)).Wait(TimeSpan.FromSeconds(20));
        }
        catch (AggregateException e)
        {
            Write($"Не удалось вернуть DNS после прошлого запуска: {e.InnerException?.Message}");
        }
        // Служба VPN от упавшей программы: VPN ещё не включён, так что любая наша служба — лишняя
        try
        {
            Task.Run(() => VpnManager.RemoveLeftoverAsync()).Wait(TimeSpan.FromSeconds(20));
        }
        catch (AggregateException e)
        {
            Write($"Не удалось убрать службу VPN после прошлого запуска: {e.InnerException?.Message}");
        }

        var routes = new TunnelRoutes(VpnManager.TunnelName);
        routes.Log += Write;
        var dns = new DnsHijack(VpnManager.TunnelName);
        dns.Log += Write;
        _dnsHijack = dns;
        WatchDnsRestore();
        _amnezia = new AmneziaProfile(Keys, new VpnManager());
        _subscription = new SubscriptionProfile(Subscriptions, _subscriptionClient, new SingBoxTunnel(), null, _settings, new ServerBenchmark());
        _subscription.Log += Write;
        _vpn = new VpnController([_amnezia, _subscription],
            () => new Router(RouteLists.Load(vpnDir, updatedDir,
                [Path.Combine(zapretLists, "list-general.txt"), Path.Combine(zapretLists, "list-google.txt")])),
            routes, dns, _settings);
        _vpn.Log += Write;

        // Игры: монитор (любая игра и полноэкранное — пауза переключений), игры из списка — через VPN
        var loaded = _settings.Load();
        _gameModeEnabled = loaded.GameMode;
        _gamesCache = loaded.Games ?? [];
        EtwGameTraffic.StopLeftover(); // сессия ETW от упавшей программы мешала бы новой
        _games = new GameMonitor(() => _gamesCache);
        _presets = () => GamePresets.Load(vpnDir, updatedDir);
        _gameRouter = new GameRouter(_settings, _vpn, ipv6: new GameIpv6Block(), presets: _presets);
        _gameRouter.Log += Write;
        _gameRouter.Saved += ReloadGames;
        _vpn.Hold = () => GameModeActive;
        _subscription.Hold = () => GameModeActive;
        _vpn.Notice += m => Notice?.Invoke(m);
        _games.Changed += OnGamesChanged;
        _ = FindGamesAsync(quiet: true);

        var checker = new HealthChecker(secret);
        _watchdog = new Watchdog(_zapret, Telegram, _vpn, checker, _settings, speed: checker,
            activity: new WindowsActivityMonitor(() => _games.Current.Busy));
        _watchdog.StatusChanged += s =>
        {
            Status = s;
            GuardAgainstDnsSpoofing();
            StatusChanged?.Invoke();
        };
        _watchdog.Log += Write;
        _parts = (WatchdogParts)(loaded.EnabledParts ?? (int)WatchdogParts.All) & WatchdogParts.All;
        if (_parts == WatchdogParts.None)
            _parts = WatchdogParts.All;
        _watchdog.Parts = () => _parts;
        Status = _watchdog.Status;
        _games.Start();
    }

    // ---------- Игры и игровой режим ----------

    private readonly GameMonitor _games;
    private readonly GameRouter _gameRouter;
    private readonly Func<GamePresets> _presets;
    private volatile IReadOnlyList<FoundGame> _found = [];

    /// <summary>Установленные игры, которые нашёл автопоиск.</summary>
    public IReadOnlyList<FoundGame> FoundGames => _found;

    public bool SearchingGames { get; private set; }

    /// <summary>Поискать установленные игры (Steam, Epic, GOG, Roblox…). Найденные узнаёт и игровой режим.</summary>
    public async Task FindGamesAsync(bool quiet = false)
    {
        if (SearchingGames)
            return;
        SearchingGames = true;
        StatusChanged?.Invoke();
        try
        {
            _found = await Task.Run(InstalledGames.Find);
            _games.SetFoundFolders(_found.Select(g => g.Path).ToList());
            if (!quiet)
                Write($"Нашёл установленных игр: {_found.Count}");
        }
        catch (Exception e)
        {
            Write($"Не удалось поискать игры: {e.Message}");
        }
        finally
        {
            SearchingGames = false;
            StatusChanged?.Invoke();
        }
    }

    /// <summary>Для этой игры есть готовый набор адресов — значит, ей обычно нужен VPN (Roblox, VRChat).</summary>
    public bool UsuallyNeedsVpn(string name, string path) => _presets().For(name, path) is not null;
    private volatile IReadOnlyList<GameEntry> _gamesCache;
    private volatile bool _gameModeEnabled;
    private bool _gameModeWas;
    private bool _listsDeferred;
    private bool _updateDeferred;
    private TimeSpan? _gamePing;
    private Timer? _pingTimer;

    /// <summary>Сообщение для человека (например, «VPN-сервер умер, перешёл на запасной») — показать в трее.</summary>
    public event Action<string>? Notice;

    /// <summary>Игровой режим включён в настройках.</summary>
    public bool GameMode => _gameModeEnabled;

    /// <summary>Игровой режим сейчас действует: он включён и идёт игра (любая) или полноэкранное приложение.</summary>
    public bool GameModeActive => _gameModeEnabled && _games.Current.Playing;

    /// <summary>Для главного окна и трея: «Игровой режим: VRChat — переключения на паузе» или null.</summary>
    public string? GameModeText => GameModeActive ? $"Игровой режим: {_games.Current.Name} — переключения на паузе" : null;

    public IReadOnlyList<GameEntry> Games => _gamesCache;

    /// <summary>Какие игры из списка сейчас запущены.</summary>
    public IReadOnlyList<GameEntry> RunningVpnGames => _games.Current.VpnGames.Select(g => g.Game).ToList();

    /// <summary>Задержка через VPN, пока идёт игра из списка (null — не мерили или не отвечает).</summary>
    public TimeSpan? GamePing => _gamePing;

    public bool VpnTunnelUp => _vpn.TunnelRunning;

    // ---------- Steam ----------

    /// <summary>
    /// Steam в исключениях zapret. Раз в 30 минут (первый раз — через 3 минуты после включения) проверяем его
    /// напрямую. Не открывается, а интернет есть — пускаем через zapret и проверяем снова; не помогло — возвращаем.
    /// </summary>
    private async Task SteamLoopAsync(CancellationToken ct)
    {
        _zapret.SteamViaZapret = _settings.Load().SteamViaZapret;
        await Task.Delay(TimeSpan.FromMinutes(3), ct);
        while (true)
        {
            try
            {
                await CheckSteamAsync(ct);
            }
            catch (Exception e) when (e is System.Net.Http.HttpRequestException or IOException or InvalidOperationException)
            {
                Write($"Steam: проверка не удалась — {e.Message}");
            }
            await Task.Delay(TimeSpan.FromMinutes(30), ct);
        }
    }

    private async Task CheckSteamAsync(CancellationToken ct)
    {
        // Через zapret уже пущен, альт перебирается или идёт игра (перезапуск zapret выкинул бы из неё) — не трогаем
        if (_zapret.SteamViaZapret || Status.State is not (ZapretState.Working or ZapretState.Partial) || GameModeActive
            || _games.Current.Playing)
            return;
        var (problem, internet) = await SteamProbe.CheckAsync(ct);
        if (problem is null || !internet)
            return;
        // Второй раз — чтобы не перестраивать списки из-за единичного сбоя
        await Task.Delay(TimeSpan.FromSeconds(20), ct);
        (problem, internet) = await SteamProbe.CheckAsync(ct);
        if (problem is null || !internet)
            return;

        Write($"Steam напрямую не открывается ({problem}) — пускаю его через zapret");
        await SetSteamViaZapretAsync(true, ct);
        await Task.Delay(TimeSpan.FromSeconds(5), ct);
        var (after, _) = await SteamProbe.CheckAsync(ct);
        if (after is null)
        {
            Write("Steam через zapret открывается — так и оставляю");
            return;
        }
        Write($"Steam и через zapret не открывается ({after}) — возвращаю как было");
        await SetSteamViaZapretAsync(false, ct);
    }

    private async Task SetSteamViaZapretAsync(bool on, CancellationToken ct)
    {
        _settings.Update(s => s.SteamViaZapret = on);
        _zapret.SteamViaZapret = on;
        // Списки читаются при запуске winws — перезапускаем текущий альт
        await _watchdog.ApplyStrategySettingsAsync(ct);
    }

    // ---------- Подмена DNS провайдером ----------

    private static readonly TimeSpan SpoofMemory = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan StandaloneDnsRetry = TimeSpan.FromMinutes(10);
    private DateTime _standaloneDnsTriedAt = DateTime.MinValue;
    private int _standaloneDnsBusy;
    private string? _standaloneDnsError;

    /// <summary>
    /// Проверка увидела, что провайдер подменяет DNS (обычный ответ «нет адреса», честный — адрес), а VPN нет
    /// или он лежит: браузер через DNS Windows получит подделку, хотя альт работает. Включаем свой DNS без VPN.
    /// </summary>
    private void GuardAgainstDnsSpoofing()
    {
        if (!IsOn || _vpn.TunnelRunning || _dnsHijack.Active || DirectNet.SpoofedHost(SpoofMemory) is not { } host)
            return;
        var now = DateTime.UtcNow;
        if (now - _standaloneDnsTriedAt < StandaloneDnsRetry || Interlocked.Exchange(ref _standaloneDnsBusy, 1) == 1)
            return;
        _standaloneDnsTriedAt = now;
        _ = Task.Run(async () =>
        {
            try
            {
                Write($"Провайдер подменяет DNS: на {host} обычный DNS говорит «такого сайта нет», а честный даёт адрес. " +
                      "Включаю свой DNS без VPN");
                if (await _dnsHijack.StartStandaloneAsync())
                    _standaloneDnsError = null;
                else
                {
                    _standaloneDnsError = _dnsHijack.LastError;
                    Write($"Свой DNS не включился: {_dnsHijack.LastError}. В браузере {host} может не открываться");
                }
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                _standaloneDnsError = e.Message;
                Write($"Свой DNS не включился: {e.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _standaloneDnsBusy, 0);
                StatusChanged?.Invoke();
            }
        });
    }

    /// <summary>
    /// Для главного окна: провайдер подменяет DNS. Свой DNS это исправил — тихая строка; не смог — предупреждение.
    /// Null — подмены не видно.
    /// </summary>
    public (string Text, bool Problem)? DnsSpoofText
    {
        get
        {
            if (!IsOn)
                return null;
            var host = DirectNet.SpoofedHost(SpoofMemory);
            var fixedByUs = _dnsHijack.Active && _dnsHijack.LastProviderMiss is { } miss && DateTime.UtcNow - miss < SpoofMemory;
            if (host is null && !fixedByUs)
                return null;
            if (_dnsHijack.Active)
                return ("Провайдер подменяет DNS — адреса беру у честного DNS", false);
            return _standaloneDnsError is { } error
                ? ($"Провайдер подменяет DNS, а свой DNS не включился ({error})", true)
                : ("Провайдер подменяет DNS — включаю свой DNS", false);
        }
    }

    public void SetGameMode(bool on)
    {
        _settings.Update(s => s.GameMode = on);
        _gameModeEnabled = on;
        Write(on ? "Игровой режим включён: пока идёт игра, программа ничего не переключает" : "Игровой режим выключен");
        OnGameModeMaybeChanged();
        StatusChanged?.Invoke();
    }

    /// <summary>Добавить игру (exe или папку). Null — добавлена, иначе причина.</summary>
    public string? AddGame(string path, string? name = null)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
            return "Такого файла или папки нет";
        var game = GameEntry.FromPath(path);
        if (!string.IsNullOrWhiteSpace(name))
            game.Name = name;
        if (_gamesCache.Any(g => g.Path.Equals(game.Path, StringComparison.OrdinalIgnoreCase)))
            return "Эта игра уже в списке";
        _settings.Update(s => (s.Games ??= []).Add(game));
        Write($"Игра добавлена: {game.Name} ({game.Path})");
        ReloadGames();
        _games.Scan();
        return null;
    }

    public void RemoveGame(string path)
    {
        _settings.Update(s => s.Games?.RemoveAll(g => g.Path.Equals(path, StringComparison.OrdinalIgnoreCase)));
        _gameRouter.Forget(path);
        Write($"Игра убрана из списка: {path}");
        ReloadGames();
        _games.Scan();
    }

    /// <summary>Кнопка «Сбросить»: забыть адреса и домены, которые программа узнала за игрой.</summary>
    public void ResetGame(string path)
    {
        _gameRouter.Forget(path);
        _settings.Update(s =>
        {
            foreach (var game in s.Games?.Where(g => g.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) ?? [])
            {
                game.LearnedAddresses = [];
                game.LearnedDomains = [];
            }
        });
        Write($"Забыл, куда ходила игра: {path}");
        ReloadGames();
    }

    private void ReloadGames()
    {
        _gamesCache = _settings.Load().Games ?? [];
        StatusChanged?.Invoke();
    }

    private void OnGamesChanged(GameScan before, GameScan after)
    {
        // Зовётся из фонового таймера: любая ошибка здесь уронила бы всю программу
        try
        {
            if (IsOn)
            {
                _gameRouter.Update(after);
                // Игра из списка запустилась, а VPN не поднят — поднять сейчас, не дожидаясь плановой проверки
                if (before.VpnGames.Count == 0 && after.VpnGames.Count > 0 && !_vpn.TunnelRunning)
                    _ = CheckNowAsync();
            }
            UpdatePingTimer(after.VpnGames.Count > 0);
            OnGameModeMaybeChanged();
        }
        catch (Exception e)
        {
            Write($"Игры: ошибка — {e.Message}");
        }
        StatusChanged?.Invoke();
    }

    private void OnGameModeMaybeChanged()
    {
        var active = GameModeActive;
        if (active == _gameModeWas)
            return;
        _gameModeWas = active;
        if (active)
        {
            Write($"{GameModeText}: стратегию и сервер не меняю, замеры и обновления отложены");
            if (_cts is { IsCancellationRequested: false } cts)
                _ = Task.Run(() => _vpn.SyncPinAsync(cts.Token));
            return;
        }
        Write("Игра закончилась — выполняю отложенное");
        _ = Task.Run(RunDeferredAsync);
    }

    /// <summary>Игра закрылась — сразу всё отложенное: проверка и перебор, списки, обновления, снова автовыбор сервера.</summary>
    private async Task RunDeferredAsync()
    {
        try
        {
            if (_cts is { IsCancellationRequested: false } cts)
            {
                await _vpn.SyncPinAsync(cts.Token);
                await CheckNowAsync();
                if (_listsDeferred)
                {
                    _listsDeferred = false;
                    await RefreshListsOnceAsync(cts.Token);
                }
            }
            if (_updateDeferred)
            {
                _updateDeferred = false;
                await CheckUpdatesAsync();
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or System.Net.Http.HttpRequestException)
        {
        }
    }

    /// <summary>Пока идёт игра из списка — раз в 30 секунд меряем задержку через VPN для карточки игры.</summary>
    private void UpdatePingTimer(bool on)
    {
        if (on && _pingTimer is null)
            _pingTimer = new Timer(_ => _ = MeasurePingAsync(), null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(30));
        else if (!on && _pingTimer is not null)
        {
            _pingTimer.Dispose();
            _pingTimer = null;
            _gamePing = null;
        }
    }

    private async Task MeasurePingAsync()
    {
        _gamePing = _vpn.TunnelRunning ? await TunnelProbe.MeasureAsync(CancellationToken.None) : null;
        StatusChanged?.Invoke();
    }

    private readonly AmneziaProfile _amnezia;
    private DnsHijack _dnsHijack = null!;
    private Timer? _dnsRetryTimer;

    /// <summary>
    /// DNS Windows вернуть до конца не вышло (адаптер был выключен и т. п.) — пробуем снова раз в 2 минуты и
    /// при каждой смене сети. И пишем в журнал, если сторож сам вернул DNS, потому что наш перестал отвечать.
    /// </summary>
    private void WatchDnsRestore()
    {
        _dnsRetryTimer = new Timer(_ => RetryDnsRestore(), null, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2));
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += (_, _) => RetryDnsRestore();
    }

    private void RetryDnsRestore() => _ = Task.Run(async () =>
    {
        try
        {
            var note = DnsRecoveryNote.Take();
            if (note is not null)
                Write(note);
            await _dnsHijack.RetryRestoreAsync();
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            Write($"Не удалось вернуть DNS Windows: {e.Message}");
        }
    });
    private readonly SubscriptionProfile _subscription;
    private readonly SubscriptionClient _subscriptionClient = new();

    public KeyStore Keys { get; } = new();
    public SubscriptionStore Subscriptions { get; } = new();
    public TelegramProxy Telegram { get; }
    public WatchdogStatus Status { get; private set; }
    public bool IsOn => _run is not null;

    /// <summary>Что-то поменялось — окна перерисовываются. Вызывается не из UI-потока.</summary>
    public event Action? StatusChanged;
    public event Action<string>? LogAdded;

    public bool WasEnabled => _settings.Load().Enabled;

    public IReadOnlyList<string> Log
    {
        get
        {
            lock (_log)
                return _log.ToList();
        }
    }

    public IReadOnlyList<string> WinwsOutput => _zapret.RecentOutput;

    // ---------- Части по отдельности (тумблеры на плитках) ----------

    private volatile WatchdogParts _parts;

    /// <summary>Какие части включены. «Включить всё» — все; тумблер при выключенной программе — только его часть.</summary>
    public WatchdogParts Parts => _parts;

    public static WatchdogParts PartOf(Service service) => service switch
    {
        Service.YouTube or Service.Discord => WatchdogParts.Zapret,
        Service.Telegram => WatchdogParts.Telegram,
        _ => WatchdogParts.Vpn,
    };

    /// <summary>Включён ли сервис: программа включена и его тумблер тоже.</summary>
    public bool ServiceOn(Service service) => IsOn && (_parts & PartOf(service)) != 0;

    /// <summary>
    /// Тумблер на плитке. Программа выключена — включаем только эту часть. Включена — добавляем или убираем часть
    /// на ходу; убрали последнюю — выключаем программу. Выбор запоминается.
    /// </summary>
    public async Task SetPartAsync(WatchdogParts part, bool on)
    {
        if (!IsOn)
        {
            if (on)
                TurnOn(part);
            return;
        }
        var next = on ? _parts | part : _parts & ~part;
        if (next == _parts)
            return;
        if (next == WatchdogParts.None)
        {
            await TurnOffAsync();
            return;
        }
        SaveParts(next);
        Write($"{PartName(part)}: {(on ? "включено" : "выключено")} тумблером");
        StatusChanged?.Invoke();
        if (_cts is { IsCancellationRequested: false } cts)
        {
            try
            {
                await Task.Run(() => _watchdog.ApplyPartsAsync(cts.Token));
            }
            catch (OperationCanceledException)
            {
            }
        }
        StatusChanged?.Invoke();
    }

    private static string PartName(WatchdogParts part) => part switch
    {
        WatchdogParts.Zapret => "YouTube и Discord",
        WatchdogParts.Telegram => "Telegram",
        _ => "VPN",
    };

    private void SaveParts(WatchdogParts parts)
    {
        _parts = parts;
        _settings.Update(s => s.EnabledParts = parts == WatchdogParts.All ? null : (int)parts);
    }

    /// <summary>
    /// Включить. <paramref name="parts"/> null — те части, что были включены в прошлый раз (запуск программы);
    /// «Включить всё» передаёт все.
    /// </summary>
    public void TurnOn(WatchdogParts? parts = null)
    {
        if (_run is not null)
            return;
        if (parts is { } wanted && wanted != WatchdogParts.None)
            SaveParts(wanted);
        _settings.Update(s => s.Enabled = true);
        Write("Включено");

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _run = Task.Run(async () =>
        {
            try
            {
                await Task.WhenAll(_watchdog.RunAsync(ct), RefreshListsLoopAsync(ct), SteamLoopAsync(ct));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (Exception e)
            {
                Write($"ОШИБКА: {e}");
            }
        }, ct);
        // Игра уже запущена — подхватить её сразу после включения
        _ = Task.Run(() =>
        {
            try
            {
                _gameRouter.Update(_games.Current);
            }
            catch (Exception e)
            {
                Write($"Игры: ошибка — {e.Message}");
            }
        });
        StatusChanged?.Invoke();
    }

    public async Task TurnOffAsync(bool remember = true)
    {
        try
        {
            _gameRouter.Update(GameScan.None);
        }
        catch (Exception e)
        {
            Write($"Игры: ошибка — {e.Message}");
        }
        if (remember)
            _settings.Update(s => s.Enabled = false);
        _cts?.Cancel();
        if (_run is not null)
            await _run;
        _run = null;
        try
        {
            await _watchdog.StopAsync(CancellationToken.None);
            // Свой DNS без VPN (от подмены провайдером) — тоже выключить и вернуть DNS Windows
            await _dnsHijack.StopAsync();
        }
        catch (Exception e)
        {
            Write($"Ошибка при остановке: {e.Message}");
        }
        _standaloneDnsError = null;
        Write("Выключено");
        StatusChanged?.Invoke();
    }

    /// <summary>Перезапустить прокси Telegram и снова предложить Telegram подключиться к нему.</summary>
    public async Task RestartTelegramAsync()
    {
        if (_cts is not { IsCancellationRequested: false } cts)
            return;
        try
        {
            await Task.Run(() => _watchdog.RestartTelegramAsync(cts.Token));
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async Task CheckNowAsync(bool manual = false)
    {
        if (_cts is not { IsCancellationRequested: false } cts)
            return;
        try
        {
            await Task.Run(() => _watchdog.CheckAsync(cts.Token, manual));
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// Вставили ключ или ссылку: сама понимает, что это. Ключ Amnezia (vpn://) проверяет и сохраняет;
    /// ссылку-подписку сначала скачивает и проверяет, что в ней есть подходящие серверы. Прежнее
    /// заменяется только после успешной проверки. Возвращает, что сохранено — для подсказки.
    /// </summary>
    /// <param name="expected">
    /// Куда вставляют: в поле «Ключ Amnezia», «Подписка» или куда угодно (кнопка на главной). Если вставили
    /// не туда — не сохраняем, а говорим, куда это вставить: так ключи разных сервисов не перепутаются.
    /// </param>
    public async Task<string> SaveKeyAsync(string text, CredentialKind expected = CredentialKind.Any)
    {
        var trimmed = text.Trim();
        var isKey = trimmed.StartsWith(KeyParser.Prefix, StringComparison.OrdinalIgnoreCase);
        if (expected == CredentialKind.Subscription && isKey)
            throw new KeyParseException("Это ключ Amnezia (vpn://…), а не ссылка-подписка — вставь его кнопкой «Вставить ключ».");
        if (expected == CredentialKind.Amnezia && !isKey)
            throw new KeyParseException(SubscriptionClient.LooksLikeSubscription(trimmed)
                ? "Это ссылка-подписка, а не ключ Amnezia — вставь её кнопкой «Вставить ссылку»."
                : "Это не ключ Amnezia. Ключ начинается с vpn:// — скопируй его целиком из сообщения.");

        if (isKey)
        {
            AwgConfig.FromKey(KeyParser.Parse(trimmed));
            var parsed = Keys.Save(trimmed);
            Write($"Ключ сохранён: {VpnProtocolInfo.DisplayName(parsed.Protocol)}");
            AfterCredentialsChanged();
            return "Ключ Amnezia вставлен";
        }

        if (!SubscriptionClient.LooksLikeSubscription(trimmed))
            throw new KeyParseException("Это не ключ и не ссылка на подписку. Ключ начинается с vpn://, ссылка — с https://");

        CachedSubscription loaded;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            loaded = await _subscriptionClient.LoadAsync(trimmed, TimeProvider.System, cts.Token);
        }
        catch (Exception e) when (e is System.Net.Http.HttpRequestException or TaskCanceledException or UriFormatException)
        {
            throw new KeyParseException($"Ссылка не открылась — проверь, что скопировал её целиком. ({e.Message})");
        }

        var parsedSub = SubscriptionParser.Parse(loaded.Body, loaded.Headers);
        if (parsedSub.Servers.Count == 0)
            throw new KeyParseException("В подписке нет серверов, с которыми умеет работать программа.");

        Subscriptions.SaveSource(trimmed);
        Subscriptions.SaveCache(loaded);
        var name = parsedSub.Title is { Length: > 0 } t ? $"«{t}»" : "";
        Write($"Подписка {name} сохранена: серверов {parsedSub.Servers.Count}" +
              (parsedSub.Skipped > 0 ? $", пропущено неподдерживаемых {parsedSub.Skipped}" : ""));
        AfterCredentialsChanged();
        return $"Подписка {name} вставлена: {parsedSub.Servers.Count} серверов";
    }

    public void DeleteKey()
    {
        Keys.Delete();
        Write("Ключ Amnezia удалён");
        AfterCredentialsChanged();
    }

    public void DeleteSubscription()
    {
        Subscriptions.Delete();
        Write("Подписка удалена");
        AfterCredentialsChanged();
    }

    private void AfterCredentialsChanged()
    {
        _vpn.ProfilesChanged();
        _ = CheckNowAsync();
    }

    /// <summary>Есть ли хоть что-то для VPN.</summary>
    public bool HasVpnCredentials => Keys.HasKey || Subscriptions.HasSubscription;

    /// <summary>Что с ключом Amnezia — человеческими словами.</summary>
    public (bool Ok, string Text) KeyState()
    {
        var key = Keys.Load();
        if (key is null)
            return (false, Keys.HasKey ? "Сохранённый ключ не читается — вставь его заново" : "Ключа нет");
        try
        {
            AwgConfig.FromKey(KeyParser.Parse(key));
            return (true, "Ключ Amnezia вставлен и подходит");
        }
        catch (KeyParseException e)
        {
            return (false, e.Message);
        }
    }

    /// <summary>Что с подпиской: название, сколько серверов, до какого числа. Без ссылки и паролей.</summary>
    public (bool Ok, string Text) SubscriptionState()
    {
        if (!Subscriptions.HasSubscription)
            return (false, "Подписки нет");
        var cache = Subscriptions.LoadCache();
        if (cache is null)
            return (false, "Подписка вставлена, но ещё не скачалась");
        var info = SubscriptionParser.Parse(cache.Body, cache.Headers);
        var title = info.Title is { Length: > 0 } t ? $"«{t}»" : "";
        var until = info.Expires is { } e ? $", до {e.ToLocalTime():dd.MM.yyyy}" : "";
        var expired = info.Expires is { } ex && ex < DateTimeOffset.UtcNow;
        return (info.Servers.Count > 0 && !expired,
            expired ? $"Подписка {title}: срок закончился{until}" : $"Подписка {title}: серверов {info.Servers.Count}{until}");
    }

    public ServiceLook Look(Service service)
    {
        var s = Status;
        if (!IsOn)
            return service == Service.Ai && !HasVpnCredentials ? ServiceLook.NeedsKey : ServiceLook.Off;

        if (service == Service.Ai && s.Vpn.State is VpnState.NoKey or VpnState.BadKey)
            return ServiceLook.NeedsKey;

        // Тумблер этой плитки выключен — сервис выключен, даже если программа работает
        if (!ServiceOn(service))
            return service == Service.Ai && !HasVpnCredentials ? ServiceLook.NeedsKey : ServiceLook.Off;

        var report = s.LastReport;
        if (report is null || !report.Services.ContainsKey(service))
            return ServiceLook.Checking;

        if (service == Service.Ai && !report[service] && s.Vpn.State == VpnState.Connecting)
            return ServiceLook.Checking;

        if (!report[service])
            return ServiceLook.NotWorking;

        // Прокси исправен, но Telegram к нему не подключён: если Telegram открыт — он не работает,
        // если закрыт — всё в порядке, просто подключится при запуске (или после «Подключить»)
        if (service == Service.Telegram && report.TelegramClients is { Count: 0 })
            return report.TelegramAppRunning ? ServiceLook.NeedsConnect : ServiceLook.AppClosed;

        return ServiceLook.Working;
    }

    public enum Overall
    {
        Off,
        Busy,
        Ok,
        Problem,
    }

    /// <summary>Одним словом — для значка в трее и уведомлений.</summary>
    public Overall OverallState()
    {
        if (!IsOn)
            return Overall.Off;
        var looks = Enum.GetValues<Service>().Select(Look).ToList();
        if (Status.State == ZapretState.Searching || looks.Contains(ServiceLook.Checking))
            return Overall.Busy;
        return looks.Any(l => l is ServiceLook.NotWorking or ServiceLook.NeedsConnect) ? Overall.Problem : Overall.Ok;
    }

    /// <summary>Текст отчёта (вкладка «Журнал» → «Скопировать отчёт»). Ключа, секретов и адреса сервера в нём нет.</summary>
    public string BuildReport()
    {
        var s = Status;
        var settings0 = _settings.Load();
        var sb = new StringBuilder();
        sb.AppendLine($"FiolKid {typeof(AppEngine).Assembly.GetName().Version}, {DateTime.Now:yyyy-MM-dd HH:mm}, {Environment.OSVersion}");
        sb.AppendLine($"Включено: {(IsOn ? "да" : "нет")}; состояние: {s.State}; стратегия: {s.StrategyId ?? "—"} ({s.StrategyNumber} из {s.StrategyCount})");
        sb.AppendLine($"VPN: {s.Vpn.State}, маршрутов {s.Vpn.RouteCount}, свой DNS: {(s.Vpn.SmartDns ? "да" : "нет")}, запасной канал: {string.Join(", ", s.Vpn.Fallback)}");
        sb.AppendLine($"VPN через: {s.Vpn.Profile ?? "—"}; {KeyState().Text}; {SubscriptionState().Text}");
        sb.AppendLine($"Игровой режим: {(GameMode ? "включён" : "выключен")}" +
                      (_games.Current.Playing ? $", сейчас идёт: {_games.Current.Busy}" : "") +
                      (Games.Count > 0 ? $"; игры через VPN: {string.Join(", ", Games.Select(g => $"{g.Name} (адресов {g.LearnedAddresses.Count}, доменов {g.LearnedDomains.Count})"))}" : ""));
        if (settings0.SteamViaZapret)
            sb.AppendLine("Steam: напрямую не открывался — пущен через zapret");
        if (DnsSpoofText is { } spoof)
            sb.AppendLine($"{spoof.Text}; свой DNS: {(_dnsHijack.Active ? _dnsHijack.Standalone ? "без VPN" : "с VPN" : "выключен")}" +
                          $"{(DirectNet.SpoofedHost(SpoofMemory) is { } spoofed ? $", последний подменённый: {spoofed}" : "")}");
        if (_vpn.Unstable)
            sb.AppendLine("DNS через VPN часто не отвечает: запросы через туннель теряются (бывает, когда ключ включён ещё на одном устройстве или сервер режет UDP)");
        foreach (var service in Enum.GetValues<Service>())
            sb.AppendLine($"{service}: {Look(service)}{(s.LastReport?.Problems.TryGetValue(service, out var p) == true ? $" — {p}" : "")}");
        if (s.LastReport is { } r)
            sb.AppendLine($"Интернет: {(r.InternetOk ? "есть" : "нет")}; ChatGPT видит: страна {r.AiCountry ?? "—"}, внешний IP {r.AiExitIp ?? "—"}; " +
                          $"к прокси Telegram подключены: {(r.TelegramClients is null ? "?" : string.Join(", ", r.TelegramClients))}");
        if (s.LastReport is { } tr)
            sb.AppendLine($"Telegram Desktop запущен: {(tr.TelegramAppRunning ? "да" : "нет")}; прокси Telegram работает: {(s.TelegramRunning ? "да" : "нет")}");
        if (s.LastError is not null)
            sb.AppendLine($"Ошибка: {s.LastError}");
        if (s.Vpn.Error is not null)
            sb.AppendLine($"VPN: {s.Vpn.Error}");

        var settings = _settings.Load();
        sb.AppendLine($"Выбор альта: {settings.EffectiveStrategyMode switch
        {
            StrategyModes.Fastest => "самый быстрый",
            StrategyModes.Manual => $"вручную «{settings.ManualStrategyId}»",
            _ => "первый рабочий",
        }}; выбор сервера подписки: {(settings.ServerAutoSelect == false ? "вручную" : "самый быстрый")}" +
                      (ChosenServers.Count > 0 ? $"; подключено через: {string.Join(", ", ChosenServers)}" : ""));
        if (settings.StrategyBenchmark is { Count: > 0 } bench)
        {
            sb.AppendLine($"--- замер альтов ({settings.StrategyBenchmarkAt?.ToLocalTime():dd.MM HH:mm}) ---");
            foreach (var e in bench.OrderByDescending(b => b.Ok).ThenBy(b => b.Milliseconds < 0 ? double.MaxValue : b.Milliseconds))
                sb.AppendLine($"{e.Id}: " + e.Milliseconds switch
                {
                    -2 => "не проверялся",
                    < 0 => "не запустился",
                    _ => $"{e.Ok} из {e.Total}, {e.Milliseconds / 1000:0.0} с",
                });
        }
        if (settings.ServerBenchmark is { Count: > 0 } servers)
        {
            sb.AppendLine($"--- замер серверов подписки ({settings.ServerBenchmarkAt?.ToLocalTime():dd.MM HH:mm}) ---");
            foreach (var e in servers)
                sb.AppendLine($"«{e.Name}» {e.Protocol}: " + (e.Works
                    ? $"{e.PingMs} мс{(e.Mbps is { } m ? $", {m} Мбит/с" : "")}{(e.Country is { } c ? $", выход {c}" : "")}"
                    : e.Problem ?? "не отвечает"));
        }
        if (CrashLog.Recent() is { } crash)
        {
            sb.AppendLine("--- последний сбой ---");
            sb.AppendLine(crash);
        }
        sb.AppendLine("--- журнал ---");
        foreach (var line in Log)
            sb.AppendLine(line);
        if (WinwsOutput.Count > 0)
        {
            sb.AppendLine("--- вывод winws ---");
            foreach (var line in WinwsOutput)
                sb.AppendLine(line);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Отчёт плюс проверка сайтов так, как их открывает браузер (IPv6, адреса из DNS, маршруты VPN).
    /// Занимает несколько секунд.
    /// </summary>
    public async Task<string> BuildFullReportAsync()
    {
        var report = BuildReport();
        var marker = "--- журнал ---";
        try
        {
            var system = await Task.Run(() => SystemDiagnostics.Build(VpnManager.TunnelName, AppPaths.InstallDir));
            var block = $"--- система ---{Environment.NewLine}{system}{Environment.NewLine}";
            var at = report.IndexOf(marker, StringComparison.Ordinal);
            report = at < 0 ? report + block : report.Insert(at, block);
        }
        catch (Exception e)
        {
            report += $"--- система ---{Environment.NewLine}не собрать: {e.Message}{Environment.NewLine}";
        }
        if (!IsOn || !HasVpnCredentials)
            return report;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var sites = await SiteProbe.RunAsync(() => _vpn.CurrentRoutes, cts.Token);
            var at = report.IndexOf(marker, StringComparison.Ordinal);
            var recent = _vpn.RecentDns;
            var block = $"--- сайты через VPN ---{Environment.NewLine}{sites}{Environment.NewLine}" +
                        (recent.Count == 0 ? "" : $"--- свой DNS: последние сайты в VPN ---{Environment.NewLine}{string.Join(Environment.NewLine, recent)}{Environment.NewLine}");
            return at < 0 ? report + block : report.Insert(at, block);
        }
        catch (OperationCanceledException)
        {
            return report + "--- сайты через VPN ---" + Environment.NewLine + "проверка не успела за 40 с" + Environment.NewLine;
        }
    }

    /// <summary>Версии того, что внутри, — для раздела «Обновления».</summary>
    public IReadOnlyList<(string Name, string Version)> ComponentVersions()
    {
        var list = new List<(string, string)>
        {
            ("Программа", typeof(AppEngine).Assembly.GetName().Version?.ToString(3) ?? "?"),
        };
        try
        {
            list.Add(("Способы обхода (zapret)", StrategyFile.Load(Path.Combine(AppPaths.ZapretDir, "strategies.json")).Source ?? "?"));
        }
        catch (InvalidDataException)
        {
            list.Add(("Способы обхода (zapret)", "не найдены"));
        }

        var versions = Path.Combine(AppPaths.InstallDir, "versions.txt");
        if (File.Exists(versions))
        {
            foreach (var line in File.ReadAllLines(versions))
            {
                var parts = line.Split('=', 2);
                if (parts.Length == 2)
                    list.Add((parts[0].Trim(), parts[1].Trim()));
            }
        }

        var blocked = Path.Combine(AppPaths.DataDir, "lists", "blocked-domains.txt");
        list.Add(("Список заблокированных сайтов", File.Exists(blocked)
            ? $"обновлён {File.GetLastWriteTime(blocked):dd.MM.yyyy HH:mm}"
            : "встроенный"));
        return list;
    }

    private async Task RefreshListsLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            // Во время игры список не обновляем: подождёт до конца игры (RunDeferredAsync)
            if (GameModeActive)
                _listsDeferred = true;
            else
                await RefreshListsOnceAsync(ct);
            await Task.Delay(ListRefreshInterval, ct);
        }
    }

    private async Task RefreshListsOnceAsync(CancellationToken ct)
    {
        try
        {
            if (await _lists.RefreshIfStaleAsync(ct))
            {
                Write("Список заблокированных сайтов обновлён");
                _vpn.ReloadLists();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Write($"Не удалось сохранить список сайтов: {e.Message}");
        }
    }

    /// <summary>Запись в журнал снаружи движка (окно, запуск).</summary>
    public void Note(string message) => Write(message);

    private void Write(string message)
    {
        var line = $"{DateTime.Now:dd.MM HH:mm:ss}  {message}";
        lock (_log)
        {
            _log.Add(line);
            if (_log.Count > MaxLogLines)
                _log.RemoveRange(0, _log.Count - MaxLogLines);
        }
        _fileLog.Write(line);
        LogAdded?.Invoke(line);
    }

    // ---------- Альты zapret ----------

    public IReadOnlyList<string> StrategyIds
    {
        get
        {
            try
            {
                return _zapret.Strategies.Select(s => s.Id).ToList();
            }
            catch (InvalidDataException)
            {
                return [];
            }
        }
    }

    public AppSettings Settings => _settings.Load();

    public void SetNewYearTheme(bool on) => _settings.Update(s => s.NewYearTheme = on);

    /// <summary>Сменить режим выбора альта. Если программа включена — применяется сразу.</summary>
    public void SetStrategyMode(string mode, string? manualId)
    {
        _settings.Update(s =>
        {
            s.StrategyMode = mode;
            if (manualId is not null)
                s.ManualStrategyId = manualId;
        });
        Write(mode switch
        {
            StrategyModes.Fastest => "Альт: выбирать самый быстрый",
            StrategyModes.Manual => $"Альт: вручную «{manualId ?? _settings.Load().ManualStrategyId}»",
            _ => "Альт: первый рабочий",
        });
        if (_cts is { IsCancellationRequested: false } cts)
            _ = Task.Run(() => _watchdog.ApplyStrategySettingsAsync(cts.Token));
    }

    /// <summary>
    /// Замерить скорость альтов сейчас (пару минут YouTube и Discord будут подтормаживать).
    /// <paramref name="all"/> — все до одного, без остановки на нескольких быстрых.
    /// </summary>
    public async Task BenchmarkStrategiesAsync(bool all = false)
    {
        if (_cts is not { IsCancellationRequested: false } cts)
            return;
        try
        {
            await Task.Run(() => _watchdog.BenchmarkAsync(cts.Token, all));
        }
        catch (OperationCanceledException)
        {
        }
    }

    // ---------- Серверы подписки ----------

    /// <summary>Серверы подписки с последним замером (если был) — для настроек. Без адресов и паролей.</summary>
    public IReadOnlyList<(ProxyServer Server, ServerScore? Score)> Servers()
    {
        var cache = Subscriptions.LoadCache();
        if (cache is null)
            return [];
        var scores = (_settings.Load().ServerBenchmark ?? []).ToDictionary(s => s.Key);
        return SubscriptionParser.Parse(cache.Body, cache.Headers).Servers
            .Select(s => (s, scores.GetValueOrDefault(s.Key)))
            .OrderByDescending(x => x.Item2?.Score ?? -1)
            .ToList();
    }

    public bool MeasuringServers => _subscription.Measuring;

    /// <summary>Через какие серверы подписки сейчас подключено.</summary>
    public IReadOnlyList<string> ChosenServers => _subscription.ChosenNames;

    /// <summary>Выбранный вручную сервер подписки не отвечает — временно идём через живые.</summary>
    public bool ManualServerDown => _subscription.ManualServerDown;

    public void SetServerChoice(bool auto, string? manualKey)
    {
        _settings.Update(s =>
        {
            s.ServerAutoSelect = auto;
            if (manualKey is not null)
                s.ManualServerKey = manualKey;
        });
        Write(auto ? "Сервер подписки: выбирать самый быстрый" : "Сервер подписки: выбран вручную");
        AfterCredentialsChanged();
    }

    public async Task MeasureServersAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var scores = await Task.Run(() => _subscription.MeasureNowAsync(cts.Token));
        if (scores is not null)
            AfterCredentialsChanged(); // переподключиться к новым лучшим серверам
    }

    // ---------- Обновления ----------

    private static readonly TimeSpan UpdateCheckInterval = TimeSpan.FromHours(6);
    private readonly Updater _updater = new();
    private readonly SemaphoreSlim _updateGate = new(1, 1);

    /// <summary>Найденное обновление (null — нет или ещё не проверяли).</summary>
    public AvailableUpdate? Update { get; private set; }

    /// <summary>Для настроек: «последняя версия», «не удалось проверить: …», «скачиваю 40%».</summary>
    public string UpdateStatus { get; private set; } = "Ещё не проверял";

    public bool UpdateBusy { get; private set; }

    /// <summary>Нашлось обновление — для уведомления в трее (один раз на версию).</summary>
    public event Action<AvailableUpdate>? UpdateFound;

    /// <summary>Проверять обновления через минуту после запуска и потом раз в 6 часов, включена программа или нет.</summary>
    public void StartUpdateChecks() => _ = Task.Run(async () =>
    {
        await Task.Delay(TimeSpan.FromMinutes(1));
        while (true)
        {
            // Во время игры не проверяем: проверим сразу после игры
            if (GameModeActive)
                _updateDeferred = true;
            else
                await CheckUpdatesAsync();
            await Task.Delay(UpdateCheckInterval);
        }
    });

    public async Task CheckUpdatesAsync()
    {
        if (!await _updateGate.WaitAsync(0))
            return;
        UpdateBusy = true;
        UpdateStatus = "Проверяю…";
        StatusChanged?.Invoke();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var found = await _updater.CheckAsync(Updater.Current, cts.Token);
            var isNew = found is not null && found.Version != Update?.Version;
            Update = found;
            UpdateStatus = found is null
                ? $"Это последняя версия (проверено в {DateTime.Now:HH:mm})"
                : $"Вышла версия {found.Version}";
            if (isNew)
            {
                Write($"Вышло обновление {found!.Version}");
                UpdateFound?.Invoke(found);
            }
        }
        catch (UpdateException e)
        {
            UpdateStatus = $"Не удалось проверить: {e.Message}";
            Write($"Обновления: {e.Message}");
        }
        catch (OperationCanceledException)
        {
            UpdateStatus = "Не удалось проверить: GitHub не ответил за минуту";
        }
        finally
        {
            UpdateBusy = false;
            _updateGate.Release();
            StatusChanged?.Invoke();
        }
    }

    /// <summary>
    /// Скачать и проверить обновление. Возвращает папку новой версии — её запускает окно, после того как
    /// программа всё выключит (см. App.InstallUpdateAsync). Null — не получилось, причина в <see cref="UpdateStatus"/>.
    /// </summary>
    public async Task<string?> DownloadUpdateAsync()
    {
        if (Update is not { } update || !await _updateGate.WaitAsync(0))
            return null;
        UpdateBusy = true;
        try
        {
            var lastShown = -1;
            var progress = new Progress<double>(p =>
            {
                var percent = (int)(p * 100);
                if (percent == lastShown)
                    return;
                lastShown = percent;
                UpdateStatus = $"Скачиваю версию {update.Version}… {percent}%";
                StatusChanged?.Invoke();
            });
            Write($"Скачиваю обновление {update.Version}");
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(20));
            var dir = await Task.Run(() => _updater.DownloadAsync(update, progress, cts.Token));
            UpdateStatus = $"Версия {update.Version} скачана и проверена — устанавливаю";
            Write($"Обновление {update.Version} скачано, подпись и архив в порядке");
            return dir;
        }
        catch (Exception e) when (e is UpdateException or IOException or UnauthorizedAccessException or InvalidDataException or OperationCanceledException)
        {
            UpdateStatus = $"Не получилось обновиться: {e.Message}";
            Write($"Обновление не скачалось: {e.Message}");
            return null;
        }
        finally
        {
            UpdateBusy = false;
            _updateGate.Release();
            StatusChanged?.Invoke();
        }
    }

    // ---------- Запуск с Windows и отчёты ----------

    public bool AutostartEnabled => Autostart.IsEnabled();

    /// <summary>Null — получилось, иначе текст ошибки.</summary>
    public string? SetAutostart(bool enabled)
    {
        var error = enabled ? Autostart.Enable(Environment.ProcessPath!) : Autostart.Disable();
        Write(error is null ? (enabled ? "Запуск вместе с Windows включён" : "Запуск вместе с Windows выключен")
            : $"Не удалось изменить запуск с Windows: {error}");
        return error;
    }

    public string LogFolder => _fileLog.Directory;

    /// <summary>Сохранить полный отчёт файлом на рабочий стол — если скопировать не получается. Возвращает путь.</summary>
    public async Task<string> SaveReportAsync()
    {
        var report = await BuildFullReportAsync();
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            $"FiolKid-отчёт-{DateTime.Now:yyyy-MM-dd-HHmm}.txt");
        await File.WriteAllTextAsync(path, report, Encoding.UTF8);
        return path;
    }
}
