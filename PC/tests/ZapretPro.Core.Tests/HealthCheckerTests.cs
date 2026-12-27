using System.Net;
using System.Net.Sockets;
using System.Text;
using ZapretPro.Core.Health;

namespace ZapretPro.Core.Tests;

public sealed class HealthCheckerTests
{
    /// <summary>
    /// «Заморозка» провайдера: заголовки и первые ~20 КБ приходят, дальше соединение молчит. Раньше проверка
    /// смотрела только заголовки и считала такой сайт открытым.
    /// </summary>
    [Fact]
    public async Task Page_that_freezes_after_20_kb_is_not_counted_as_open()
    {
        await using var server = new TinyServer(totalLength: 500_000, sendBytes: 20 * 1024);
        using var http = new HttpClient();

        var problem = await HealthChecker.OpenAsync(http, server.Url, default, requestLimit: TimeSpan.FromSeconds(2));

        Assert.NotNull(problem);
        Assert.Contains("оборвалась", problem);
    }

    [Fact]
    public async Task Short_page_that_arrives_whole_is_open()
    {
        await using var server = new TinyServer(totalLength: 3000, sendBytes: 3000);
        using var http = new HttpClient();

        Assert.Null(await HealthChecker.OpenAsync(http, server.Url, default, requestLimit: TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Long_page_is_open_after_probe_bytes_without_waiting_for_the_rest()
    {
        await using var server = new TinyServer(totalLength: 2_000_000, sendBytes: HealthChecker.ProbeBytes + 1024);
        using var http = new HttpClient();

        Assert.Null(await HealthChecker.OpenAsync(http, server.Url, default, requestLimit: TimeSpan.FromSeconds(5)));
    }

    /// <summary>Отдаёт заголовок с длиной <c>totalLength</c>, но шлёт только <c>sendBytes</c> и замолкает.</summary>
    private sealed class TinyServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        public TinyServer(int totalLength, int sendBytes)
        {
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";
            _loop = ServeAsync(totalLength, sendBytes);
        }

        public string Url { get; }

        private async Task ServeAsync(int totalLength, int sendBytes)
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                var stream = client.GetStream();
                var reader = new StreamReader(stream, Encoding.ASCII);
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(_stop.Token)))
                {
                }
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {totalLength}\r\n\r\n"), _stop.Token);
                await stream.WriteAsync(new byte[sendBytes], _stop.Token);
                await Task.Delay(Timeout.Infinite, _stop.Token);
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            await _loop;
        }
    }
}
