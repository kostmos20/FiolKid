using System.Net;
using System.Text.Json.Nodes;
using ZapretPro.Core.Dns;
using ZapretPro.Core.Health;
using ZapretPro.Core.Key;
using ZapretPro.Core.Vpn;

namespace ZapretPro.Core.Tests;

public sealed class VpnTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "OdnaKnopkaTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    // ---------- AwgConfig ----------

    [Fact]
    public void AwgConfig_from_key_keeps_amnezia_params_and_replaces_routing()
    {
        var key = KeyParser.Parse(SyntheticKey.Build(SyntheticKey.Config("amnezia-awg", "amnezia-awg")));

        var config = AwgConfig.FromKey(key);
        var conf = config.ToConf(["1.2.3.4/32", "5.6.0.0/16"]);

        Assert.Equal("203.0.113.10", config.EndpointHost);
        Assert.Contains("Jc = 4", conf);
        Assert.Contains("H4 = 1520812435", conf);
        Assert.Contains("I2 = <b 0x00>", conf);
        Assert.Contains($"PrivateKey = {SyntheticKey.FakeSecret}=", conf);
        Assert.Contains("PresharedKey = FAKE-PSK=", conf);
        Assert.Contains("Endpoint = 203.0.113.10:51820", conf);
        Assert.Contains("AllowedIPs = 1.2.3.4/32, 5.6.0.0/16", conf);
        Assert.Contains("MTU = 1376", conf);

        Assert.DoesNotContain("0.0.0.0/0", conf);
        Assert.DoesNotContain("DNS", conf);
        Assert.DoesNotContain("$", conf);
        Assert.DoesNotContain("I1", conf);
        Assert.DoesNotContain("PostUp", conf);
        Assert.DoesNotContain("calc.exe", conf);
    }

    [Fact]
    public void AwgConfig_ToString_has_no_secrets()
    {
        var config = AwgConfig.Parse(SyntheticKey.AwgText);

        Assert.DoesNotContain(SyntheticKey.FakeSecret, config.ToString());
        Assert.DoesNotContain("203.0.113.10", config.ToString());
    }

    [Fact]
    public void AwgConfig_keeps_mtu_from_text_over_default()
    {
        var conf = AwgConfig.Parse(SyntheticKey.AwgText.Replace("Jc = 4", "Jc = 4\nMTU = 1280"), "1376").ToConf(["1.1.1.1/32"]);

        Assert.Contains("MTU = 1280", conf);
        Assert.DoesNotContain("MTU = 1376", conf);
    }

    [Fact]
    public void AwgConfig_handles_hostname_and_ipv6_endpoints()
    {
        Assert.Equal("vpn.example.com", AwgConfig.Parse(SyntheticKey.AwgText.Replace("203.0.113.10:51820", "vpn.example.com:443")).EndpointHost);
        Assert.Equal("2001:db8::1", AwgConfig.Parse(SyntheticKey.AwgText.Replace("203.0.113.10:51820", "[2001:db8::1]:443")).EndpointHost);
    }

    [Theory]
    [InlineData("PrivateKey")]
    [InlineData("Address")]
    [InlineData("PublicKey")]
    [InlineData("Endpoint")]
    public void AwgConfig_rejects_config_without_required_field(string field)
    {
        var text = string.Join('\n', SyntheticKey.AwgText.Split('\n').Where(l => !l.TrimStart().StartsWith(field + " ")));

        Assert.Throws<KeyParseException>(() => AwgConfig.Parse(text));
    }

    [Fact]
    public void AwgConfig_rejects_non_awg_key_and_key_without_config()
    {
        var xray = KeyParser.Parse(SyntheticKey.Build(SyntheticKey.Config("amnezia-xray", "amnezia-xray")));
        Assert.Throws<KeyParseException>(() => AwgConfig.FromKey(xray));

        var config = SyntheticKey.Config("amnezia-awg", "amnezia-awg");
        ((JsonObject)config["containers"]![0]!["awg"]!).Remove("last_config");
        var empty = KeyParser.Parse(SyntheticKey.Build(config));
        Assert.Throws<KeyParseException>(() => AwgConfig.FromKey(empty));
    }

    // ---------- Router ----------

    private static RouteLists Lists() => new()
    {
        Domains = new Dictionary<RouteSet, IReadOnlyList<string>>
        {
            [RouteSet.Ai] = ["chatgpt.com", "claude.ai", "dead.example"],
            [RouteSet.Blocked] = [],
            [RouteSet.Telegram] = ["telegram.org"],
            [RouteSet.YouTube] = [],
            [RouteSet.Discord] = ["discord.com"],
        },
        Networks = new Dictionary<RouteSet, IReadOnlyList<IPNetwork>>
        {
            [RouteSet.Ai] = [IPNetwork.Parse("160.79.104.0/23")],
            [RouteSet.Blocked] = [],
            [RouteSet.Telegram] = [IPNetwork.Parse("149.154.160.0/20")],
            [RouteSet.YouTube] = [IPNetwork.Parse("142.250.0.0/15"), IPNetwork.Parse("203.0.113.0/24")],
            [RouteSet.Discord] = [],
        },
    };

    private sealed class FakeDns
    {
        public Dictionary<string, string[]> Answers { get; } = new()
        {
            ["chatgpt.com"] = ["104.18.32.47", "2606:4700::6812:202f"],
            ["claude.ai"] = ["160.79.104.10"],
            ["telegram.org"] = ["149.154.167.99"],
            ["discord.com"] = ["162.159.135.232"],
        };

        public Task<IPAddress[]> Resolve(string host, CancellationToken ct) =>
            Answers.TryGetValue(host, out var ips)
                ? Task.FromResult(ips.Select(IPAddress.Parse).ToArray())
                : Task.FromException<IPAddress[]>(new System.Net.Sockets.SocketException(11001));
    }

    private sealed class FakeTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 10, 21, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task Router_routes_only_ai_by_default()
    {
        var router = new Router(Lists(), new FakeDns().Resolve);

        var plan = await router.ComputeAsync(new HashSet<RouteSet> { RouteSet.Ai }, "203.0.113.10", default);

        // claude.ai уже внутри подсети 160.79.104.0/23, IPv6 и несуществующий домен отброшены
        Assert.Equal(["104.18.32.47/32", "160.79.104.0/23"], plan.AllowedIps);
    }

    [Fact]
    public async Task Router_adds_fallback_sets()
    {
        var router = new Router(Lists(), new FakeDns().Resolve);

        var plan = await router.ComputeAsync(new HashSet<RouteSet> { RouteSet.Ai, RouteSet.Telegram, RouteSet.Discord }, "198.51.100.7", default);

        Assert.Contains("149.154.160.0/20", plan.AllowedIps);
        Assert.Contains("162.159.135.232/32", plan.AllowedIps);
        Assert.DoesNotContain("149.154.167.99/32", plan.AllowedIps); // уже покрыт подсетью Telegram
    }

    [Fact]
    public async Task Router_never_routes_vpn_server_into_tunnel()
    {
        var dns = new FakeDns();
        dns.Answers["vpn.example.com"] = ["203.0.113.10"];
        dns.Answers["chatgpt.com"] = ["203.0.113.10", "104.18.32.47"];
        var router = new Router(Lists(), dns.Resolve);

        var plan = await router.ComputeAsync(new HashSet<RouteSet> { RouteSet.Ai, RouteSet.YouTube }, "vpn.example.com", default);

        Assert.DoesNotContain("203.0.113.10/32", plan.AllowedIps);
        Assert.DoesNotContain("203.0.113.0/24", plan.AllowedIps);
        Assert.Contains("142.250.0.0/15", plan.AllowedIps);
        Assert.Contains(plan.Warnings, w => w.Contains("203.0.113.0/24"));
    }

    [Fact]
    public async Task Router_remembers_rotating_cdn_addresses_for_a_week()
    {
        var dns = new FakeDns();
        var time = new FakeTime();
        var router = new Router(Lists(), dns.Resolve, time);
        var ai = new HashSet<RouteSet> { RouteSet.Ai };

        await router.ComputeAsync(ai, "203.0.113.10", default);
        dns.Answers["chatgpt.com"] = ["104.18.33.47"];
        time.Now += TimeSpan.FromDays(6);
        var plan = await router.ComputeAsync(ai, "203.0.113.10", default);
        Assert.Contains("104.18.32.47/32", plan.AllowedIps);
        Assert.Contains("104.18.33.47/32", plan.AllowedIps);

        time.Now += TimeSpan.FromDays(2);
        plan = await router.ComputeAsync(ai, "203.0.113.10", default);
        Assert.DoesNotContain("104.18.32.47/32", plan.AllowedIps);
        Assert.Contains("104.18.33.47/32", plan.AllowedIps);
    }

    [Fact]
    public async Task Router_skips_private_addresses()
    {
        var dns = new FakeDns();
        dns.Answers["chatgpt.com"] = ["192.168.1.1", "127.0.0.1", "104.18.32.47"];
        var router = new Router(Lists(), dns.Resolve);

        var plan = await router.ComputeAsync(new HashSet<RouteSet> { RouteSet.Ai }, "203.0.113.10", default);

        Assert.Equal(["104.18.32.47/32", "160.79.104.0/23"], plan.AllowedIps);
    }

    [Fact]
    public void RouteLists_reads_bundled_files()
    {
        var lists = RouteLists.Load(Path.Combine(AppContext.BaseDirectory, "data", "vpn"));

        Assert.Contains("chatgpt.com", lists.Domains[RouteSet.Ai]);
        Assert.Contains("claude.ai", lists.Domains[RouteSet.Ai]);
        Assert.Contains(IPNetwork.Parse("149.154.160.0/20"), lists.Networks[RouteSet.Telegram]);
        Assert.True(lists.Networks[RouteSet.YouTube].Count > 20);
        Assert.Contains("discord.com", lists.Domains[RouteSet.Discord]);
        Assert.All(lists.Domains.Values.SelectMany(d => d), d => Assert.DoesNotContain(" ", d));
    }

    [Fact]
    public void Bundled_blocked_list_excludes_what_zapret_and_proxy_already_handle()
    {
        var zapretLists = Path.Combine(_dir, "zapret");
        Directory.CreateDirectory(zapretLists);
        File.WriteAllText(Path.Combine(zapretLists, "list-google.txt"), "youtube.com\ngooglevideo.com\nytimg.com\nggpht.com\nyoutu.be\n");
        File.WriteAllText(Path.Combine(zapretLists, "list-general.txt"), "^dns.google\ndiscord.com\n");

        var lists = RouteLists.Load(Path.Combine(AppContext.BaseDirectory, "data", "vpn"), null,
            [Path.Combine(zapretLists, "list-google.txt"), Path.Combine(zapretLists, "list-general.txt")]);
        var blocked = lists.Domains[RouteSet.Blocked];

        Assert.Contains("instagram.com", blocked);
        Assert.Contains("www.instagram.com", blocked);
        Assert.Contains("facebook.com", blocked);
        Assert.True(blocked.Count > 1000);
        Assert.DoesNotContain("youtube.com", blocked);
        Assert.DoesNotContain("googlevideo.com", blocked);
        Assert.DoesNotContain(blocked, d => d.EndsWith(".youtube.com") || d.EndsWith(".googlevideo.com"));
        Assert.DoesNotContain(blocked, d => d.StartsWith('.'));
        Assert.True(lists.Networks[RouteSet.Blocked].Count > 10);
    }

    [Fact]
    public void Blocked_list_prefers_downloaded_copy_and_drops_telegram_domains()
    {
        var builtIn = Path.Combine(_dir, "builtin");
        var updated = Path.Combine(_dir, "updated");
        Directory.CreateDirectory(builtIn);
        Directory.CreateDirectory(updated);
        File.WriteAllText(Path.Combine(builtIn, "ai-domains.txt"), "chatgpt.com");
        File.WriteAllText(Path.Combine(builtIn, "telegram-domains.txt"), "telegram.org\nt.me");
        File.WriteAllText(Path.Combine(builtIn, "blocked-domains.txt"), "old.example");
        File.WriteAllText(Path.Combine(updated, "blocked-domains.txt"), "# шапка\nnew.example\nweb.telegram.org\nt.me\n.ua\nwww.site.example");

        var blocked = RouteLists.Load(builtIn, updated).Domains[RouteSet.Blocked];

        Assert.Equal(["new.example", "www.new.example", "www.site.example"], blocked);
    }

    [Fact]
    public void Own_sites_stay_in_vpn_after_list_update_and_are_not_cut_by_zapret_lists()
    {
        var builtIn = Path.Combine(_dir, "builtin");
        var updated = Path.Combine(_dir, "updated");
        Directory.CreateDirectory(builtIn);
        Directory.CreateDirectory(updated);
        File.WriteAllText(Path.Combine(builtIn, "ai-domains.txt"), "chatgpt.com");
        File.WriteAllText(Path.Combine(builtIn, "blocked-domains.txt"), "old.example");
        File.WriteAllText(Path.Combine(builtIn, RouteLists.OwnFile), "# наши сайты\nsklad.example.org\n5.6.7.0/24");
        File.WriteAllText(Path.Combine(updated, "blocked-domains.txt"), "new.example");
        // Свежая копия «нашего» списка в папке обновлений игнорируется
        File.WriteAllText(Path.Combine(updated, RouteLists.OwnFile), "evil.example");
        // Даже если хостлист zapret накроет домен — наш сайт всё равно через VPN
        var zapret = Path.Combine(_dir, "list-general.txt");
        File.WriteAllText(zapret, "example.org");

        var lists = RouteLists.Load(builtIn, updated, [zapret]);
        var blocked = lists.Domains[RouteSet.Blocked];

        Assert.Contains("sklad.example.org", blocked);
        Assert.Contains("new.example", blocked);
        Assert.DoesNotContain("evil.example", blocked);
        Assert.Contains(IPNetwork.Parse("5.6.7.0/24"), lists.Networks[RouteSet.Blocked]);
        Assert.Equal(RouteSet.Blocked, new DomainMatcher(blocked.Select(d => (d, RouteSet.Blocked))).Match("app.sklad.example.org"));
    }

    [Fact]
    public void Warehouse_site_on_a_russian_server_goes_direct()
    {
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "data", "vpn", RouteLists.OwnFile)));
        var lists = RouteLists.Load(Path.Combine(AppContext.BaseDirectory, "data", "vpn"));
        var matcher = new DomainMatcher(lists.Domains[RouteSet.Blocked].Select(d => (d, RouteSet.Blocked)));

        Assert.Null(matcher.Match("app.skladkomforta.dpdns.org"));
    }

    [Fact]
    public void Invoice_site_on_workers_dev_goes_through_vpn()
    {
        // Провайдеры обрывают workers.dev после 16 КБ: HTML приходит, скрипты сайта — нет
        var lists = RouteLists.Load(Path.Combine(AppContext.BaseDirectory, "data", "vpn"));
        var matcher = new DomainMatcher(lists.Domains[RouteSet.Blocked].Select(d => (d, RouteSet.Blocked)));

        Assert.Equal(RouteSet.Blocked, matcher.Match("finansi.planrazrabotki.workers.dev"));
        Assert.Equal(RouteSet.Blocked, matcher.Match("workers.dev"));
        Assert.Null(matcher.Match("notworkers.dev"));
        // Подсети Cloudflare целиком не добавляем — они общие для тысяч сайтов
        Assert.DoesNotContain(lists.Networks[RouteSet.Blocked], n => n.Contains(IPAddress.Parse("104.21.41.167")));
    }

    [Fact]
    public async Task ListUpdater_downloads_once_a_day_and_rejects_garbage()
    {
        var time = new FakeTime();
        var calls = 0;
        var answer = string.Join('\n', Enumerable.Range(0, 600).Select(i => $"site{i}.example"));
        var updater = new ListUpdater(_dir, (url, _) =>
        {
            calls++;
            return Task.FromResult(url.EndsWith("inside-raw.lst") ? answer : "157.240.0.0/16\n31.13.24.0/21\n" +
                string.Join('\n', Enumerable.Range(1, 10).Select(i => $"10.{i}.0.0/16")));
        }, time);

        Assert.True(await updater.RefreshIfStaleAsync(default));
        Assert.Equal(4, calls); // два списка сайтов, подсети и наборы игр
        Assert.Contains("site599.example", File.ReadAllText(Path.Combine(_dir, "blocked-domains.txt")));

        // Через час — не качаем снова
        time.Now += TimeSpan.FromHours(1);
        Assert.False(await updater.RefreshIfStaleAsync(default));
        Assert.Equal(4, calls); // два списка сайтов, подсети и наборы игр

        // Через сутки пришёл обрезок — старый список остаётся
        time.Now += TimeSpan.FromDays(1);
        answer = "only.example";
        await updater.RefreshIfStaleAsync(default);
        Assert.Contains("site599.example", File.ReadAllText(Path.Combine(_dir, "blocked-domains.txt")));
    }

    [Fact]
    public async Task ListUpdater_keeps_old_list_when_offline()
    {
        var updater = new ListUpdater(_dir, (_, _) => Task.FromException<string>(new HttpRequestException("нет сети")));

        Assert.False(await updater.RefreshIfStaleAsync(default));
        Assert.False(File.Exists(Path.Combine(_dir, "blocked-domains.txt")));
    }

    [Fact]
    public async Task Router_drops_subnets_inside_wider_ones()
    {
        var lists = Lists();
        var nets = (Dictionary<RouteSet, IReadOnlyList<IPNetwork>>)lists.Networks;
        nets[RouteSet.Telegram] = [IPNetwork.Parse("149.154.167.0/24"), IPNetwork.Parse("149.154.160.0/20"), IPNetwork.Parse("149.154.167.99/32")];
        var router = new Router(lists, new FakeDns().Resolve);

        var plan = await router.ComputeAsync(new HashSet<RouteSet> { RouteSet.Telegram }, "203.0.113.10", default);

        Assert.Equal(["149.154.160.0/20"], plan.AllowedIps);
    }

    [Fact]
    public void RouteLists_accepts_cidr_and_ip_lines_in_domain_files()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "ai-domains.txt"), "# комментарий\nchatgpt.com  # хвост\n1.2.3.0/24\n5.6.7.8\nCLAUDE.AI\n");

        var lists = RouteLists.Load(_dir);

        Assert.Equal(["chatgpt.com", "claude.ai"], lists.Domains[RouteSet.Ai]);
        Assert.Equal([IPNetwork.Parse("1.2.3.0/24"), IPNetwork.Parse("5.6.7.8/32")], lists.Networks[RouteSet.Ai]);
        Assert.Empty(lists.Domains[RouteSet.Telegram]);
    }

    // ---------- VpnController ----------

    private sealed class FakeTunnel : IVpnTunnel
    {
        public List<string> Started { get; } = [];
        public int Stops { get; private set; }
        public TunnelHealth Health { get; set; } = TunnelHealth.Connected;
        public bool FailStart { get; set; }
        public string? LastError { get; private set; }
        private bool _running;

        public Task<bool> StartAsync(string conf, CancellationToken ct)
        {
            Started.Add(conf);
            _running = !FailStart;
            LastError = FailStart ? "служба не встала" : null;
            return Task.FromResult(_running);
        }

        public Task StopAsync(CancellationToken ct)
        {
            Stops++;
            _running = false;
            return Task.CompletedTask;
        }

        public Task<TunnelHealth> GetHealthAsync(CancellationToken ct) =>
            Task.FromResult(_running ? Health : TunnelHealth.Stopped);

        public void Crash() => _running = false;
    }

    private sealed class FakeRoutes : IRouteTable
    {
        private readonly HashSet<IPNetwork> _routes = [];
        public int Resets { get; private set; }
        public IReadOnlyList<string> Installed => _routes.Select(r => r.ToString()).Order().ToList();
        public void Reset()
        {
            Resets++;
            _routes.Clear();
        }
        public bool Add(IPNetwork network) => _routes.Add(network) || true;
        public void Sync(IReadOnlyCollection<IPNetwork> wanted)
        {
            _routes.Clear();
            _routes.UnionWith(wanted);
        }
    }

    private sealed class FakeDnsHijack : IDnsHijack
    {
        public bool Active { get; private set; }
        public string? LastError { get; private set; }
        public bool FailStart { get; set; }
        public int Starts { get; private set; }
        public Func<string, RouteSet?> Classify { get; private set; } = _ => null;
        public Func<IReadOnlyList<IPAddress>, RouteSet, Task> OnResolved { get; private set; } = (_, _) => Task.CompletedTask;

        public Task<bool> StartAsync(Func<string, RouteSet?> classify, Func<IReadOnlyList<IPAddress>, RouteSet, Task> onResolved, Func<bool> tunnelUp)
        {
            Starts++;
            if (FailStart)
            {
                LastError = "порт 53 занят";
                return Task.FromResult(false);
            }
            Active = true;
            Classify = classify;
            OnResolved = onResolved;
            return Task.FromResult(true);
        }

        public void UpdateClassifier(Func<string, RouteSet?> classify) => Classify = classify;

        public IReadOnlyList<string> Recent => [];

        public bool Unstable => false;

        public Task RetryRestoreAsync() => Task.CompletedTask;

        public int TunnelStops { get; private set; }

        public void TunnelStopping() => TunnelStops++;

        public string? NameOf(IPAddress address) => null;

        public Task StopAsync()
        {
            Active = false;
            return Task.CompletedTask;
        }
    }

    private readonly List<string> _otherVpns = [];

    private (VpnController Vpn, FakeTunnel Tunnel, KeyStore Keys, FakeTime Time) Controller() => Controller(out _, out _);

    private (VpnController Vpn, FakeTunnel Tunnel, KeyStore Keys, FakeTime Time) Controller(out FakeRoutes routes, out FakeDnsHijack dnsHijack)
    {
        var keys = new KeyStore(Path.Combine(_dir, "key.bin"));
        var tunnel = new FakeTunnel();
        var time = new FakeTime();
        var dns = new FakeDns();
        routes = new FakeRoutes();
        dnsHijack = new FakeDnsHijack();
        var vpn = new VpnController([new AmneziaProfile(keys, tunnel)], () => new Router(Lists(), dns.Resolve, time), routes, dnsHijack,
            time: time, handshakeWait: TimeSpan.Zero, otherVpns: () => _otherVpns);
        return (vpn, tunnel, keys, time);
    }

    [Fact]
    public async Task Controller_blames_other_running_vpn()
    {
        var (vpn, tunnel, keys, _) = Controller();
        keys.Save(SyntheticKey.Build(SyntheticKey.Config("amnezia-awg", "amnezia-awg")));
        tunnel.FailStart = true;
        _otherVpns.Add("AmneziaVPN (AmneziaVPN TUN)");

        var status = await vpn.ApplyAsync(NoFallback, default);

        Assert.Equal(VpnState.Failed, status.State);
        Assert.StartsWith("Включён другой VPN (AmneziaVPN (AmneziaVPN TUN))", status.Error);
        Assert.Contains("служба не встала", status.Error);
    }

    [Fact]
    public void Failure_is_taken_from_the_error_line_not_from_shutdown_noise()
    {
        const string dump = """
            2026-10-21 23:09:38.100000: [TUN] [FiolKid] Starting AmneziaWG/3.1.0
            2026-10-21 23:09:38.200000: [TUN] [FiolKid] Unable to set ips: The object already exists.
            2026-10-21 23:09:38.300000: [TUN] [FiolKid] Routine: encryption worker 1 - stopped
            2026-10-21 23:10:42.000000: [TUN] [Other] Unable to do something else
            2026-10-21 23:10:42.100000: [TUN] [FiolKid] Starting AmneziaWG/3.1.0
            2026-10-21 23:10:42.110000: [TUN] [FiolKid] Creating network adapter
            2026-10-21 23:10:42.120000: [TUN] [FiolKid] Unable to set ips: The object already exists.
            2026-10-21 23:10:42.126965: [TUN] [FiolKid] Routine: encryption worker 3 - stopped
            2026-10-21 23:10:42.126965: [TUN] [FiolKid] Routine: encryption worker 2 - stopped
            2026-10-21 23:10:42.130000: [TUN] [FiolKid] Shutting down
            """;

        Assert.Equal("[FiolKid] Unable to set ips: The object already exists.", VpnManager.FailureFromLog(dump, "FiolKid"));
        Assert.Equal("журнал AmneziaWG пуст", VpnManager.FailureFromLog("", "FiolKid"));
    }

    [Fact]
    public void Other_vpn_adapters_are_recognised_but_ours_and_regular_ones_are_not()
    {
        var found = OtherVpn.Filter(
        [
            ("Ethernet", "Realtek PCIe GbE Family Controller"),
            ("FiolKid", "AmneziaWG Tunnel"),
            ("AmneziaVPN", "AmneziaVPN TUN"),
            ("Wi-Fi", "Intel(R) Wi-Fi 6 AX201"),
            ("wg0", "WireGuard Tunnel"),
        ], "FiolKid");

        Assert.Equal(["AmneziaVPN (AmneziaVPN TUN)", "wg0 (WireGuard Tunnel)"], found);
    }

    private static readonly IReadOnlySet<RouteSet> NoFallback = new HashSet<RouteSet>();

    [Fact]
    public async Task Controller_without_key_does_nothing()
    {
        var (vpn, tunnel, _, _) = Controller();

        var status = await vpn.ApplyAsync(NoFallback, default);

        Assert.Equal(VpnState.NoKey, status.State);
        Assert.Empty(tunnel.Started);
        Assert.False(vpn.HasKey);
    }

    [Fact]
    public async Task Controller_with_unsupported_key_explains_why()
    {
        var (vpn, tunnel, keys, _) = Controller();
        keys.Save(SyntheticKey.Build(SyntheticKey.Config("amnezia-xray", "amnezia-xray")));

        var status = await vpn.ApplyAsync(NoFallback, default);

        Assert.Equal(VpnState.BadKey, status.State);
        Assert.Contains("AmneziaWG", status.Error);
        Assert.Empty(tunnel.Started);
    }

    [Fact]
    public async Task Controller_starts_tunnel_once_with_table_off_and_manages_routes_itself()
    {
        var (vpn, tunnel, keys, time) = Controller(out var routes, out var dns);
        keys.Save(SyntheticKey.Build(SyntheticKey.Config("amnezia-awg", "amnezia-awg")));

        var status = await vpn.ApplyAsync(NoFallback, default);

        Assert.Equal(VpnState.Connected, status.State);
        Assert.True(status.SmartDns);
        Assert.Single(tunnel.Started);
        Assert.Contains("AllowedIPs = 0.0.0.0/0", tunnel.Started[0]);
        Assert.Contains("Table = off", tunnel.Started[0]);
        // Подсеть нейросетей и DNS Cloudflare для вопросов через VPN. При самом первом запуске наш DNS
        // включается после туннеля, поэтому адреса доменов в этот раз узнаются заранее, как раньше.
        Assert.Contains("160.79.104.0/23", routes.Installed);
        Assert.Contains("1.1.1.1/32", routes.Installed);
        Assert.Contains("1.0.0.1/32", routes.Installed);
        Assert.True(dns.Active);

        time.Now += TimeSpan.FromMinutes(30);
        await vpn.ApplyAsync(NoFallback, default);
        Assert.Single(tunnel.Started);
        Assert.Equal(1, dns.Starts);
    }

    [Fact]
    public async Task During_game_mode_new_config_waits_and_tunnel_is_not_restarted()
    {
        var (vpn, tunnel, keys, _) = Controller();
        keys.Save(SyntheticKey.Build(SyntheticKey.Config("amnezia-awg", "amnezia-awg")));
        await vpn.ApplyAsync(NoFallback, default);
        Assert.Single(tunnel.Started);

        // Ключ сменился (например, знакомый выдал новый сервер) посреди игры
        var hold = true;
        vpn.Hold = () => hold;
        var changed = SyntheticKey.Config("amnezia-awg", "amnezia-awg").ToJsonString().Replace("203.0.113.10", "203.0.113.77");
        keys.Save(SyntheticKey.Build((System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(changed)!));
        await vpn.ApplyAsync(NoFallback, default);
        Assert.Single(tunnel.Started);

        // Игра закончилась — переподключаемся с новым конфигом
        hold = false;
        await vpn.ApplyAsync(NoFallback, default);
        Assert.Equal(2, tunnel.Started.Count);
        Assert.Contains("203.0.113.77", tunnel.Started[1]);
    }

    [Fact]
    public async Task Game_addresses_and_domains_go_through_vpn_only_while_the_game_runs()
    {
        var (vpn, _, keys, _) = Controller(out var routes, out var dns);
        keys.Save(SyntheticKey.Build(SyntheticKey.Config("amnezia-awg", "amnezia-awg")));
        await vpn.ApplyAsync(NoFallback, default);

        vpn.SetGameTargets([IPAddress.Parse("45.1.2.3")], ["vrchat.cloud"], []);
        Assert.Contains("45.1.2.3/32", routes.Installed);
        Assert.Equal(RouteSet.Games, dns.Classify("api.vrchat.cloud"));

        // Новый адрес игры — маршрут сразу; повторно — уже есть
        Assert.True(vpn.AddGameAddress(IPAddress.Parse("45.9.9.9")));
        Assert.False(vpn.AddGameAddress(IPAddress.Parse("45.9.9.9")));
        Assert.False(vpn.AddGameAddress(IPAddress.Parse("192.168.1.20"))); // локальная сеть — никогда
        await dns.OnResolved([IPAddress.Parse("45.7.7.7")], RouteSet.Games);
        Assert.Contains("45.7.7.7/32", routes.Installed);

        // Плановая сверка маршрутов их не убирает
        await vpn.ApplyAsync(NoFallback, default);
        Assert.Contains("45.9.9.9/32", routes.Installed);

        // Игра закрылась
        vpn.SetGameTargets([], [], []);
        await vpn.ApplyAsync(NoFallback, default);
        Assert.DoesNotContain("45.1.2.3/32", routes.Installed);
        Assert.DoesNotContain("45.9.9.9/32", routes.Installed);
        Assert.Null(dns.Classify("api.vrchat.cloud"));
    }

    [Fact]
    public async Task Fallback_changes_routes_without_reconnecting_vpn()
    {
        var (vpn, tunnel, keys, _) = Controller(out var routes, out var dns);
        keys.Save(SyntheticKey.Build(SyntheticKey.Config("amnezia-awg", "amnezia-awg")));
        await vpn.ApplyAsync(NoFallback, default);
        Assert.Null(dns.Classify("telegram.org"));

        await vpn.ApplyAsync(new HashSet<RouteSet> { RouteSet.Telegram }, default);
        Assert.Contains("149.154.160.0/20", routes.Installed);
        Assert.Equal(RouteSet.Telegram, dns.Classify("web.telegram.org"));

        await vpn.ApplyAsync(NoFallback, default);
        Assert.DoesNotContain("149.154.160.0/20", routes.Installed);
        Assert.Null(dns.Classify("web.telegram.org"));
        Assert.Single(tunnel.Started);
    }

    [Fact]
    public async Task Addresses_found_by_our_dns_are_routed_including_subdomains()
    {
        var (vpn, _, keys, _) = Controller(out var routes, out var dns);
        keys.Save(SyntheticKey.Build(SyntheticKey.Config("amnezia-awg", "amnezia-awg")));
        await vpn.ApplyAsync(NoFallback, default);

        Assert.Equal(RouteSet.Ai, dns.Classify("chatgpt.com"));
        Assert.Equal(RouteSet.Ai, dns.Classify("cdn.assets.chatgpt.com"));
        Assert.Null(dns.Classify("ya.ru"));

        await dns.OnResolved([IPAddress.Parse("104.18.32.47"), IPAddress.Parse("192.168.1.1"), IPAddress.Parse("203.0.113.10")], RouteSet.Ai);

        Assert.Contains("104.18.32.47/32", routes.Installed);
        Assert.DoesNotContain("192.168.1.1/32", routes.Installed);   // локальный адрес
        Assert.DoesNotContain("203.0.113.10/32", routes.Installed);  // сам VPN-сервер

        // Узнанный адрес переживает пересчёт маршрутов
        await vpn.ApplyAsync(NoFallback, default);
        Assert.Contains("104.18.32.47/32", routes.Installed);
    }

    [Fact]
    public async Task Learned_addresses_of_fallback_set_leave_with_the_fallback()
    {
        var (vpn, _, keys, _) = Controller(out var routes, out var dns);
        keys.Save(SyntheticKey.Build(SyntheticKey.Config("amnezia-awg", "amnezia-awg")));
        var telegram = new HashSet<RouteSet> { RouteSet.Telegram };
        await vpn.ApplyAsync(telegram, default);

        await dns.OnResolved([IPAddress.Parse("95.161.76.100")], RouteSet.Telegram);
        Assert.Contains("95.161.76.100/32", routes.Installed);

        await vpn.ApplyAsync(NoFallback, default);
        Assert.DoesNotContain("95.161.76.100/32", routes.Installed);
    }

    [Fact]
    public async Task Without_our_dns_domains_are_resolved_in_advance()
    {
        var (vpn, _, keys, _) = Controller(out var routes, out var dns);
        dns.FailStart = true;
        keys.Save(SyntheticKey.Build(SyntheticKey.Config("amnezia-awg", "amnezia-awg")));

        var status = await vpn.ApplyAsync(NoFallback, default);
        Assert.False(status.SmartDns);

        // Второй проход: DNS не включился — адреса нейросетей узнаём заранее, как раньше
        await vpn.ApplyAsync(NoFallback, default);
        Assert.Contains("104.18.32.47/32", routes.Installed);
        Assert.Equal(1, dns.Starts); // повтор не раньше чем через 10 минут
    }

    [Fact]
    public async Task Our_dns_is_switched_off_with_vpn()
    {
        var (vpn, _, keys, _) = Controller(out _, out var dns);
        keys.Save(SyntheticKey.Build(SyntheticKey.Config("amnezia-awg", "amnezia-awg")));
        await vpn.ApplyAsync(NoFallback, default);
        Assert.True(dns.Active);

        await vpn.StopAsync(default);

        Assert.False(dns.Active);
    }

    [Fact]
    public async Task Controller_restarts_crashed_tunnel_and_picks_up_new_key()
    {
        var (vpn, tunnel, keys, _) = Controller();
        keys.Save(SyntheticKey.Build(SyntheticKey.Config("amnezia-awg", "amnezia-awg")));
        await vpn.ApplyAsync(NoFallback, default);

        tunnel.Crash();
        await vpn.ApplyAsync(NoFallback, default);
        Assert.Equal(2, tunnel.Started.Count);

        var config = SyntheticKey.Config("amnezia-awg", "amnezia-awg");
        var awg = (JsonObject)config["containers"]![0]!["awg"]!;
        awg["last_config"] = JsonNode.Parse(awg["last_config"]!.GetValue<string>())!.AsObject()
            .Also(o => o["config"] = SyntheticKey.AwgText.Replace("51820", "443")).ToJsonString();
        keys.Save(SyntheticKey.Build(config));
        await vpn.ApplyAsync(NoFallback, default);

        Assert.Equal(3, tunnel.Started.Count);
        Assert.Contains("Endpoint = 203.0.113.10:443", tunnel.Started[2]);
    }

    [Fact]
    public async Task Controller_reports_silent_server_and_failed_start()
    {
        var (vpn, tunnel, keys, time) = Controller();
        keys.Save(SyntheticKey.Build(SyntheticKey.Config("amnezia-awg", "amnezia-awg")));

        // Сразу после запуска молчание сервера — это ещё «подключаюсь», а не поломка
        tunnel.Health = TunnelHealth.NoHandshake;
        var connecting = await vpn.ApplyAsync(NoFallback, default);
        Assert.Equal(VpnState.Connecting, connecting.State);
        Assert.Null(connecting.Error);

        time.Now += TimeSpan.FromMinutes(2);
        var silent = await vpn.ApplyAsync(NoFallback, default);
        Assert.Equal(VpnState.ServerNotResponding, silent.State);
        Assert.Contains("одном устройстве", silent.Error);

        tunnel.Health = TunnelHealth.Connected;
        Assert.Equal(VpnState.Connected, (await vpn.ApplyAsync(NoFallback, default)).State);

        tunnel.Crash();
        tunnel.FailStart = true;
        var status = await vpn.ApplyAsync(NoFallback, default);
        Assert.Equal(VpnState.Failed, status.State);
        Assert.Equal("служба не встала", status.Error);
    }

    [Fact]
    public async Task Controller_stops_tunnel_when_key_removed()
    {
        var (vpn, tunnel, keys, _) = Controller();
        keys.Save(SyntheticKey.Build(SyntheticKey.Config("amnezia-awg", "amnezia-awg")));
        await vpn.ApplyAsync(NoFallback, default);

        keys.Delete();
        var status = await vpn.ApplyAsync(NoFallback, default);

        Assert.Equal(VpnState.NoKey, status.State);
        Assert.Equal(1, tunnel.Stops);
    }

    // ---------- Проверка нейросетей ----------

    [Theory]
    [InlineData("fl=1\nh=chatgpt.com\nip=1.2.3.4\nloc=NL\ntls=TLSv1.3\n", "NL")]
    [InlineData("loc=ru\n", "RU")]
    [InlineData("ip=1.2.3.4\n", null)]
    public void Trace_country_is_parsed(string trace, string? expected)
    {
        Assert.Equal(expected, HealthChecker.ParseTraceCountry(trace));
    }

    [Theory]
    [InlineData("NL", true)]
    [InlineData("MD", true)]
    [InlineData("RU", false)]
    [InlineData("BY", false)]
    [InlineData(null, false)]
    public void Ai_works_only_from_supported_countries(string? country, bool ok)
    {
        Assert.Equal(ok, HealthChecker.IsAiCountryOk(country));
    }
}

internal static class TestExtensions
{
    public static T Also<T>(this T value, Action<T> action)
    {
        action(value);
        return value;
    }
}
