using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using ZapretPro.Core.Vpn;

namespace ZapretPro.Core.Dns;

/// <summary>
/// Наш DNS на 127.0.0.1 и ::1. Вопросы о сайтах, которые идут через VPN (и любых их поддоменах),
/// задаёт DNS Cloudflare через туннель — провайдер не может подменить ответ, — и, прежде чем ответить
/// браузеру, добавляет полученные адреса в маршруты VPN. На IPv6-вопросы о них отвечает «адресов нет»:
/// туннель только IPv4, и браузер иначе ушёл бы по IPv6 мимо него. Остальные вопросы уходят
/// прежнему DNS (провайдера или роутера) как есть — российские сайты резолвятся как обычно.
/// Любая ошибка — пересылаем прежнему DNS: интернет не должен ломаться из-за нашего DNS.
/// <para>
/// Провайдер может подменять ответы (с декабря 2026 в России так перехватывают UDP-запросы про YouTube и
/// WhatsApp: «такого сайта нет»). На «нет адреса» от прежнего DNS переспрашиваем честные: 9.9.9.9 и 8.8.8.8
/// по TCP, потом DNS-over-HTTPS по прямому IP, потом DNS через VPN. Так свой DNS полезен и без VPN.
/// </para>
/// </summary>
public sealed class SmartDns : IAsyncDisposable
{
    public static readonly IPEndPoint[] SecureUpstreams =
        [new(IPAddress.Parse("1.1.1.1"), 53), new(IPAddress.Parse("1.0.0.1"), 53)];

    /// <summary>
    /// Имя для самопроверки «наш DNS жив»: отвечаем на него сами, сразу. Зона .invalid зарезервирована —
    /// настоящего сайта с таким именем быть не может.
    /// </summary>
    public const string HealthName = "fiolkid-health.invalid";

    /// <summary>По ответу на это имя Firefox решает, включать ли свой DNS-over-HTTPS.</summary>
    public const string FirefoxCanary = "use-application-dns.net";

    /// <summary>Честные DNS по TCP: перехват в России бьёт по UDP, ответы по TCP почти всегда настоящие.</summary>
    public static readonly IPEndPoint[] HonestTcpUpstreams =
        [new(IPAddress.Parse("9.9.9.9"), 53), new(IPAddress.Parse("8.8.8.8"), 53)];

    /// <summary>DNS-over-HTTPS по прямому IP — если и TCP на 53 закрыт.</summary>
    private static readonly Uri[] DohUrls = [new("https://1.1.1.1/dns-query"), new("https://9.9.9.9/dns-query")];
    private static readonly TimeSpan DohTimeout = TimeSpan.FromSeconds(3);
    private static readonly Lazy<HttpClient> DohClient = new(() => new HttpClient(new SocketsHttpHandler
    {
        UseProxy = false,
        ConnectTimeout = DohTimeout,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    }) { Timeout = DohTimeout });

    /// <summary>Где узнать настоящий адрес, когда прежний DNS сказал «нет». Подменяется в тестах.</summary>
    internal Func<byte[], CancellationToken, Task<(byte[]? Answer, string Source)>> AskHonest { get; set; } = AskHonestAsync;

    // На каждый способ (UDP, затем TCP): вместе меньше, чем Windows ждёт ответа нашего DNS
    private static readonly TimeSpan UpstreamTimeout = TimeSpan.FromSeconds(1.5);

    private readonly int _port;
    private IReadOnlyList<IPEndPoint> _normalUpstreams;
    private readonly HashSet<string> _healthSeen = [];
    private readonly IReadOnlyList<IPEndPoint> _secureUpstreams;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Socket> _udp = [];
    private readonly List<TcpListener> _tcp = [];
    private readonly List<Task> _loops = [];

    /// <summary>Через какой набор VPN идёт домен (null — мимо VPN). Меняется на лету, когда включается запасной режим.</summary>
    public Func<string, RouteSet?> Classify { get; set; } = _ => null;

    /// <summary>Узнали адреса сайта, идущего через VPN: добавить маршруты до того, как браузер к ним пойдёт.</summary>
    public Func<IReadOnlyList<IPAddress>, RouteSet, Task> OnResolved { get; set; } = (_, _) => Task.CompletedTask;

    /// <summary>Работает ли туннель: если нет, вопросы о сайтах из списков тоже идут прежнему DNS.</summary>
    public Func<bool> TunnelUp { get; set; } = () => false;

    public event Action<string>? Log;

    public SmartDns(IReadOnlyList<IPEndPoint> normalUpstreams, int port = 53, IReadOnlyList<IPEndPoint>? secureUpstreams = null)
    {
        _port = port;
        // Сам себе пересылать нельзя — получилась бы петля
        _normalUpstreams = WithoutSelf(normalUpstreams, port);
        _secureUpstreams = secureUpstreams ?? SecureUpstreams;
    }

    private static List<IPEndPoint> WithoutSelf(IReadOnlyList<IPEndPoint> upstreams, int port) =>
        upstreams.Where(e => !(IPAddress.IsLoopback(e.Address) && e.Port == port)).ToList();

    // Какое имя последним дало этот адрес: игра подключилась к адресу — узнаём, что это за сервер
    private const int MaxNames = 4000;
    private readonly Dictionary<IPAddress, string> _names = [];

    private void Remember(string name, byte[] answer)
    {
        IReadOnlyList<IPAddress> addresses;
        try
        {
            addresses = DnsMessage.ReadARecords(answer);
        }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            return;
        }
        lock (_names)
        {
            if (_names.Count > MaxNames)
                _names.Clear();
            foreach (var ip in addresses)
                _names[ip] = name;
        }
    }

    /// <summary>Имя, по которому недавно спрашивали этот адрес, или null.</summary>
    public string? NameOf(IPAddress address)
    {
        lock (_names)
            return _names.GetValueOrDefault(address);
    }

    /// <summary>Сменилась сеть — обычные вопросы теперь пересылать DNS новой сети.</summary>
    public void UpdateUpstreams(IReadOnlyList<IPEndPoint> normalUpstreams)
    {
        var list = WithoutSelf(normalUpstreams, _port);
        if (list.Count > 0)
            _normalUpstreams = list;
    }

    public IReadOnlyList<IPEndPoint> NormalUpstreams => _normalUpstreams;

    /// <summary>
    /// Дошёл ли до нас вопрос о проверочном имени (поддомен <see cref="HealthName"/>). Так проверяем, что
    /// Windows действительно спрашивает наш DNS, а не только что он отвечает.
    /// </summary>
    public bool SawHealthCheck(string name)
    {
        lock (_healthSeen)
            return _healthSeen.Contains(name.ToLowerInvariant());
    }

    /// <summary>Занимает порт на 127.0.0.1 и ::1. Бросает SocketException, если порт занят другой программой.</summary>
    public void Start()
    {
        foreach (var address in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
        {
            var udp = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                udp.Bind(new IPEndPoint(address, _port));
            }
            catch (SocketException) when (address.Equals(IPAddress.IPv6Loopback))
            {
                udp.Dispose(); // IPv6 выключен в системе — хватит и IPv4
                continue;
            }
            _udp.Add(udp);
            _loops.Add(UdpLoopAsync(udp));

            var tcp = new TcpListener(address, _port);
            tcp.Start();
            _tcp.Add(tcp);
            _loops.Add(TcpLoopAsync(tcp));
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        foreach (var socket in _udp)
            socket.Dispose();
        foreach (var listener in _tcp)
            listener.Stop();
        try
        {
            await Task.WhenAll(_loops);
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
    }

    /// <summary>Ответ на один запрос. Отдельно от сокетов — чтобы проверять тестами.</summary>
    internal async Task<byte[]> HandleAsync(byte[] query, CancellationToken ct)
    {
        if (!DnsMessage.TryReadQuestion(query, out var name, out var type, out _))
            return await ForwardAsync(query, _normalUpstreams, ct) ?? DnsMessage.ServerFailure(query);

        if (name == HealthName)
            return DnsMessage.EmptyAnswer(query);
        // Канарейка Firefox: «такого имени нет» — и Firefox выключает свой DNS-over-HTTPS, спрашивает наш DNS.
        // Иначе он узнавал бы адреса мимо нас, и сайты из списков не уходили бы в VPN
        if (name.Equals(FirefoxCanary, StringComparison.OrdinalIgnoreCase))
            return DnsMessage.NameNotFound(query);
        if (name.EndsWith("." + HealthName, StringComparison.OrdinalIgnoreCase))
        {
            lock (_healthSeen)
            {
                if (_healthSeen.Count > 100)
                    _healthSeen.Clear();
                _healthSeen.Add(name.ToLowerInvariant());
            }
            return DnsMessage.EmptyAnswer(query);
        }

        var tunnelUp = TunnelUp();
        var set = tunnelUp ? Classify(name) : null;
        if (set is null)
        {
            var plain = await ForwardAsync(query, _normalUpstreams, ct);
            if (NoAddress(plain, type) && WorthAskingTunnel(name) && !HonestMissFresh(name, type))
            {
                // Провайдер подменил ответ «такого сайта нет» (так бывает с www.youtube.com) или промолчал —
                // берём адрес у честных DNS. Сам сайт по-прежнему идёт напрямую, через zapret
                var (honest, honestSource) = await AskHonest(query, ct);
                if ((honest is null || NoAddress(honest, type)) && tunnelUp)
                    (honest, honestSource) = (await ForwardAsync(query, _secureUpstreams, ct), "DNS через VPN");
                if (honest is not null && !NoAddress(honest, type))
                {
                    NoteProviderMiss(name, honestSource);
                    plain = DnsMessage.WithId(honest, DnsMessage.Id(query));
                }
                else
                    NoteHonestMiss(name, type);
            }
            if (plain is null)
                return DnsMessage.ServerFailure(query);
            Remember(name, plain);
            return plain;
        }

        // Только IPv4 через туннель: IPv6 и HTTPS-записи (в них подсказки адресов IPv6) — пусто
        if (type is DnsMessage.TypeAaaa or DnsMessage.TypeHttps)
            return DnsMessage.EmptyAnswer(query);

        var answer = await ForwardAsync(query, _secureUpstreams, ct);
        var source = "";
        if (answer is not null)
        {
            lock (_goodAnswers)
                _goodAnswers[(name, type)] = (answer, DateTime.UtcNow);
        }
        else
        {
            NoteSecureFailure(name);
            // Провайдер даёт «свои» адреса (у Cloudflare — региональные для России): через VPN они
            // часто не отвечают или выдают страну RU. Поэтому сначала — прошлый ответ, полученный через VPN
            answer = RememberedAnswer(name, type, query);
            source = " [прошлый ответ через VPN]";
            if (answer is null)
            {
                // Совсем нечего отдать — адрес берём у обычного DNS, но сайт всё равно ведём в VPN
                answer = await ForwardAsync(query, _normalUpstreams, ct);
                source = " [адрес от DNS провайдера]";
                if (answer is null)
                    return DnsMessage.ServerFailure(query);
            }
        }

        var addresses = DnsMessage.ReadARecords(answer);
        Remember(name, answer);
        Remember($"{name} → {(addresses.Count == 0 ? "нет адресов" : string.Join(",", addresses))} ({set}){source}");
        if (addresses.Count > 0)
        {
            try
            {
                await OnResolved(addresses, set.Value);
            }
            catch (Exception e)
            {
                Log?.Invoke($"Не удалось добавить маршрут для {name}: {e.Message}");
            }
        }
        return answer;
    }

    /// <summary>
    /// Ответа нет, «такого имени нет», сбой — или на вопрос об IPv4 ни одного настоящего адреса IPv4
    /// (заглушки 0.0.0.0 и 127.x — тоже подмена).
    /// </summary>
    internal static bool NoAddress(byte[]? answer, ushort type)
    {
        if (answer is null || answer.Length < 12)
            return true;
        var code = answer[3] & 0x0F;
        if (code is 2 or 3)
            return true;
        if (type != DnsMessage.TypeA || code != 0)
            return false;
        try
        {
            return DnsMessage.ReadARecords(answer).All(a => IPAddress.IsLoopback(a) || a.Equals(IPAddress.Any));
        }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            return true;
        }
    }

    /// <summary>
    /// Честные DNS по очереди: 9.9.9.9 и 8.8.8.8 по TCP (сразу оба), потом DoH по прямому IP. Null — никто
    /// не дал адреса.
    /// </summary>
    internal static async Task<(byte[]? Answer, string Source)> AskHonestAsync(byte[] query, CancellationToken ct)
    {
        DnsMessage.TryReadQuestion(query, out _, out var type, out _);
        var tcp = await ForwardTcpAsync(query, HonestTcpUpstreams, ct);
        if (tcp is not null && !NoAddress(tcp, type))
            return (tcp, "9.9.9.9/8.8.8.8 по TCP");
        foreach (var url in DohUrls)
        {
            var doh = await AskDohAsync(query, url, ct);
            if (doh is not null && !NoAddress(doh, type))
                return (doh, $"DoH {url.Host}");
        }
        return (tcp, "");
    }

    /// <summary>Все серверы сразу и только по TCP: UDP провайдер перехватывает.</summary>
    internal static async Task<byte[]?> ForwardTcpAsync(byte[] query, IReadOnlyList<IPEndPoint> upstreams, CancellationToken ct)
    {
        DnsMessage.TryReadQuestion(query, out _, out var type, out _);
        var pending = upstreams.Select(async u =>
        {
            try
            {
                var answer = await AskTcpAsync(query, u, ct);
                return answer is not null && DnsMessage.IsResponseTo(answer, query) ? answer : null;
            }
            catch (Exception e) when (e is SocketException or IOException or OperationCanceledException)
            {
                return null;
            }
        }).ToList();
        byte[]? fallback = null;
        while (pending.Count > 0)
        {
            var done = await Task.WhenAny(pending);
            pending.Remove(done);
            var answer = await done;
            if (answer is not null && !NoAddress(answer, type))
                return answer;
            fallback ??= answer;
        }
        return fallback;
    }

    private static async Task<byte[]?> AskDohAsync(byte[] query, Uri url, CancellationToken ct)
    {
        try
        {
            // По RFC 8484 id в DoH-запросе — 0; ответ потом получит id исходного вопроса
            var body = DnsMessage.WithId(query, 0);
            using var content = new ByteArrayContent(body);
            content.Headers.ContentType = new("application/dns-message");
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
            request.Headers.Accept.ParseAdd("application/dns-message");
            using var response = await DohClient.Value.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                return null;
            var answer = await response.Content.ReadAsByteArrayAsync(ct);
            return answer.Length >= 12 ? answer : null;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or SocketException)
        {
            return null;
        }
    }

    // Имена, о которых и честные DNS сказали «нет»: опечатки и мёртвые сайты не переспрашиваем каждый раз
    private static readonly TimeSpan HonestMissLifetime = TimeSpan.FromMinutes(10);
    private readonly Dictionary<(string Name, ushort Type), DateTime> _honestMisses = [];

    private bool HonestMissFresh(string name, ushort type)
    {
        lock (_honestMisses)
            return _honestMisses.TryGetValue((name, type), out var at) && DateTime.UtcNow - at < HonestMissLifetime;
    }

    private void NoteHonestMiss(string name, ushort type)
    {
        lock (_honestMisses)
        {
            if (_honestMisses.Count > 2000)
                _honestMisses.Clear();
            _honestMisses[(name, type)] = DateTime.UtcNow;
        }
    }

    /// <summary>Когда последний раз провайдер не дал адрес, а честный DNS дал (подмена). Null — не было.</summary>
    public DateTime? LastProviderMiss { get; private set; }

    private static readonly string[] LocalSuffixes =
        [".local", ".lan", ".home", ".internal", ".localdomain", ".corp", ".arpa", ".invalid", ".test"];

    /// <summary>Только настоящие сайты: имена локальной сети и компьютеров в VPN не отправляем.</summary>
    internal static bool WorthAskingTunnel(string name) =>
        name.Contains('.') && !LocalSuffixes.Any(s => name.EndsWith(s, StringComparison.OrdinalIgnoreCase));

    private DateTime _lastProviderMissLog = DateTime.MinValue;

    private void NoteProviderMiss(string name, string source)
    {
        Remember($"{name}: DNS провайдера не дал адрес — взял у {source} (сайт идёт мимо VPN)");
        var now = DateTime.UtcNow;
        LastProviderMiss = now;
        lock (_recent)
        {
            if (now - _lastProviderMissLog < LogQuietPeriod)
                return;
            _lastProviderMissLog = now;
        }
        Log?.Invoke($"Провайдер подменяет DNS: не дал адрес {name} — беру настоящий у {source}, " +
                    "сам сайт идёт напрямую через zapret");
    }

    // Последние ответы, полученные через туннель: выручают, когда туннель на минуту перестал отвечать на DNS
    private static readonly TimeSpan GoodAnswerLifetime = TimeSpan.FromHours(12);
    private readonly Dictionary<(string Name, ushort Type), (byte[] Answer, DateTime At)> _goodAnswers = [];

    private byte[]? RememberedAnswer(string name, ushort type, byte[] query)
    {
        lock (_goodAnswers)
        {
            if (!_goodAnswers.TryGetValue((name, type), out var good) || DateTime.UtcNow - good.At > GoodAnswerLifetime)
                return null;
            return DnsMessage.WithId(good.Answer, DnsMessage.Id(query));
        }
    }

    // Сколько раз за последние минуты DNS через VPN не ответил: много — значит, туннель работает с перебоями
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LogQuietPeriod = TimeSpan.FromMinutes(10);
    private const int UnstableAfter = 5;
    private readonly Queue<DateTime> _secureFailures = new();
    private DateTime _lastFailureLog = DateTime.MinValue;
    private DateTime _lastUnstableLog = DateTime.MinValue;

    /// <summary>DNS через VPN часто не отвечает — туннель работает с перебоями.</summary>
    public bool Unstable
    {
        get
        {
            lock (_secureFailures)
            {
                Prune(DateTime.UtcNow);
                return _secureFailures.Count >= UnstableAfter;
            }
        }
    }

    /// <summary>
    /// Не пишем в журнал каждый промах (их бывают десятки в минуту): первый — и одно предупреждение,
    /// если промахов стало много.
    /// </summary>
    private void NoteSecureFailure(string name)
    {
        var now = DateTime.UtcNow;
        string? message = null;
        lock (_secureFailures)
        {
            _secureFailures.Enqueue(now);
            Prune(now);
            if (_secureFailures.Count >= UnstableAfter && now - _lastUnstableLog >= LogQuietPeriod)
            {
                _lastUnstableLog = now;
                message = "VPN-сервер отвечает с перебоями: запросы через туннель часто теряются. С ключом Amnezia так чаще всего бывает, " +
                          "когда этот же ключ включён ещё на одном устройстве; с подпиской программа сама замерит серверы и перейдёт на живые.";
            }
            else if (now - _lastFailureLog >= LogQuietPeriod)
            {
                _lastFailureLog = now;
                message = $"DNS через VPN не ответил ({name}) — отдаю прошлый ответ через VPN, а если его нет — адрес от обычного DNS; сайт всё равно идёт через VPN";
            }
        }
        if (message is not null)
            Log?.Invoke(message);
    }

    private void Prune(DateTime now)
    {
        while (_secureFailures.Count > 0 && now - _secureFailures.Peek() > FailureWindow)
            _secureFailures.Dequeue();
    }

    private readonly Queue<string> _recent = new();

    /// <summary>Последние вопросы о сайтах через VPN — для отчёта: видно, что куда пошло.</summary>
    public IReadOnlyList<string> Recent
    {
        get
        {
            lock (_recent)
                return _recent.ToArray();
        }
    }

    private void Remember(string line)
    {
        lock (_recent)
        {
            _recent.Enqueue($"{DateTime.Now:dd.MM HH:mm:ss} {line}");
            while (_recent.Count > 20)
                _recent.Dequeue();
        }
    }

    /// <summary>
    /// Спрашивает все вышестоящие DNS сразу и берёт первый пригодный ответ; null — не ответил никто.
    /// Каждый сервер — сначала по UDP, при молчании по TCP: в туннеле UDP иногда теряется, а TCP проходит.
    /// </summary>
    internal static async Task<byte[]?> ForwardAsync(byte[] query, IReadOnlyList<IPEndPoint> upstreams, CancellationToken ct)
    {
        if (upstreams.Count == 0)
            return null;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = upstreams.Select(u => AskUpstreamAsync(query, u, stop.Token)).ToList();
        var all = pending.ToArray();
        try
        {
            while (pending.Count > 0)
            {
                var completed = await Task.WhenAny(pending);
                pending.Remove(completed);
                var answer = await completed;
                if (answer is not null)
                    return answer;
            }
            ct.ThrowIfCancellationRequested();
            return null;
        }
        finally
        {
            stop.Cancel();
            await Task.WhenAll(all);
        }
    }

    private static async Task<byte[]?> AskUpstreamAsync(byte[] query, IPEndPoint upstream, CancellationToken ct)
    {
        try
        {
            var answer = await AskUdpAsync(query, upstream, ct);
            if (answer is not null && !DnsMessage.IsTruncated(answer))
                return answer;
        }
        catch (Exception e) when (e is SocketException or IOException or OperationCanceledException)
        {
            // UDP может теряться отдельно от TCP
        }
        if (ct.IsCancellationRequested)
            return null;
        try
        {
            var answer = await AskTcpAsync(query, upstream, ct);
            return answer is not null && DnsMessage.IsResponseTo(answer, query) && !DnsMessage.IsTruncated(answer)
                ? answer : null;
        }
        catch (Exception e) when (e is SocketException or IOException or OperationCanceledException)
        {
            return null;
        }
    }

    private static async Task<byte[]?> AskUdpAsync(byte[] query, IPEndPoint upstream, CancellationToken ct)
    {
        using var socket = new Socket(upstream.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(UpstreamTimeout);
        await socket.ConnectAsync(upstream, timeout.Token);
        await socket.SendAsync(query, SocketFlags.None, timeout.Token);
        var buffer = new byte[4096];
        while (true)
        {
            var received = await socket.ReceiveAsync(buffer, SocketFlags.None, timeout.Token);
            var answer = buffer[..received];
            if (DnsMessage.IsResponseTo(answer, query))
                return answer;
        }
    }

    internal static async Task<byte[]?> AskTcpAsync(byte[] query, IPEndPoint upstream, CancellationToken ct)
    {
        using var client = new TcpClient(upstream.AddressFamily);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(UpstreamTimeout);
        await client.ConnectAsync(upstream, timeout.Token);
        var stream = client.GetStream();
        await WriteFramedAsync(stream, query, timeout.Token);
        return await ReadFramedAsync(stream, timeout.Token);
    }

    private async Task UdpLoopAsync(Socket socket)
    {
        var buffer = new byte[4096];
        var any = new IPEndPoint(socket.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any, 0);
        while (!_stop.IsCancellationRequested)
        {
            SocketReceiveFromResult received;
            try
            {
                received = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, _stop.Token);
            }
            catch (SocketException)
            {
                continue; // ICMP «порт недоступен» от прошлого ответа — не повод останавливаться
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            var query = buffer[..received.ReceivedBytes];
            var client = received.RemoteEndPoint;
            _ = Task.Run(async () =>
            {
                try
                {
                    var answer = await HandleAsync(query, _stop.Token);
                    await socket.SendToAsync(answer, SocketFlags.None, client, _stop.Token);
                }
                catch (Exception e) when (e is SocketException or ObjectDisposedException or OperationCanceledException
                                          or ArgumentException)
                {
                }
            });
        }
    }

    private async Task TcpLoopAsync(TcpListener listener)
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                // Сбой одного входящего соединения — не повод перестать отвечать по TCP
                await Task.Delay(100);
                continue;
            }
            _ = Task.Run(async () =>
            {
                using (client)
                {
                    try
                    {
                        var stream = client.GetStream();
                        var query = await ReadFramedAsync(stream, _stop.Token);
                        if (query is not null)
                            await WriteFramedAsync(stream, await HandleAsync(query, _stop.Token), _stop.Token);
                    }
                    catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ArgumentException)
                    {
                    }
                }
            });
        }
    }

    /// <summary>DNS по TCP: 2 байта длины, затем сообщение.</summary>
    private static async Task<byte[]?> ReadFramedAsync(Stream stream, CancellationToken ct)
    {
        var length = new byte[2];
        await stream.ReadExactlyAsync(length, ct);
        var message = new byte[BinaryPrimitives.ReadUInt16BigEndian(length)];
        await stream.ReadExactlyAsync(message, ct);
        return message.Length >= 12 ? message : null;
    }

    private static async Task WriteFramedAsync(Stream stream, byte[] message, CancellationToken ct)
    {
        var framed = new byte[2 + message.Length];
        BinaryPrimitives.WriteUInt16BigEndian(framed, (ushort)message.Length);
        message.CopyTo(framed, 2);
        await stream.WriteAsync(framed, ct);
    }
}
