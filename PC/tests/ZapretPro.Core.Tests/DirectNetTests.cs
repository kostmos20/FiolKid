using System.Net;
using System.Net.Sockets;
using ZapretPro.Core.Health;

namespace ZapretPro.Core.Tests;

public sealed class DirectNetTests
{
    [Fact]
    public async Task When_provider_dns_gives_nothing_windows_is_asked()
    {
        // DNS провайдера не ответил (или ответил пустотой, как бывает с YouTube) — адрес берём у Windows
        var asked = new List<string>();
        var addresses = await DirectNet.ResolveAsync("www.youtube.com", [], default, (host, _) =>
        {
            asked.Add(host);
            return Task.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Parse("142.250.1.1")]);
        });

        Assert.Equal(["www.youtube.com"], asked);
        Assert.Equal([IPAddress.Parse("142.250.1.1")], addresses);
    }

    [Fact]
    public async Task Last_good_answer_is_used_when_dns_gives_nothing_this_time()
    {
        var host = $"flaky-{Guid.NewGuid():N}.example";
        IReadOnlyList<IPAddress> answer = [IPAddress.Parse("142.250.2.2")];
        Assert.Equal(answer, await DirectNet.ResolveAsync(host, [], default, (_, _) => Task.FromResult(answer)));

        // Провайдер в этот раз адреса не отдал — берём прошлый, а не «альт не работает»
        var again = await DirectNet.ResolveAsync(host, [], default, (_, _) => Task.FromResult<IReadOnlyList<IPAddress>>([]));
        Assert.Equal(answer, again);
    }

    [Fact]
    public async Task Provider_that_says_no_such_site_while_honest_dns_knows_it_is_reported_as_spoofing()
    {
        DirectNet.ForgetSpoof();
        // DNS провайдера на 127.0.0.1: на любой вопрос — «такого сайта нет» (NXDOMAIN)
        using var provider = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var request = await provider.ReceiveAsync();
                    var answer = (byte[])request.Buffer.Clone();
                    answer[2] = 0x81;
                    answer[3] = 0x83;
                    await provider.SendAsync(answer, request.RemoteEndPoint);
                }
            }
            catch (ObjectDisposedException)
            {
            }
        });
        var host = $"spoofed-{Guid.NewGuid():N}.example";
        var systemAsked = false;

        var addresses = await DirectNet.ResolveAsync(host, [(IPEndPoint)provider.Client.LocalEndPoint!], default,
            (_, _) =>
            {
                systemAsked = true;
                return Task.FromResult<IReadOnlyList<IPAddress>>([]);
            },
            (_, _) => Task.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Parse("142.250.3.3")]));

        Assert.Equal([IPAddress.Parse("142.250.3.3")], addresses);
        Assert.False(systemAsked);
        Assert.Equal(host, DirectNet.SpoofedHost(TimeSpan.FromMinutes(1)));
        DirectNet.ForgetSpoof();
    }

    [Fact]
    public async Task Stub_addresses_count_as_not_found()
    {
        var addresses = await DirectNet.ResolveAsync($"stub-{Guid.NewGuid():N}.example", [], default,
            (_, _) => Task.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Any, IPAddress.Loopback]));

        Assert.Empty(addresses);
    }
}
