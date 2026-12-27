using ZapretPro.Core.Zapret;

namespace ZapretPro.Core.Tests;

public sealed class SteamListsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "OdnaKnopkaTests", Guid.NewGuid().ToString("N"));

    public SteamListsTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllLines(Path.Combine(_dir, "list-exclude.txt"),
            ["pusher.com", "twitch.tv", "steampowered.com", "steamcommunity.com", "steamusercontent.com", "nvidia.com", "steamserver.net"]);
        File.WriteAllLines(Path.Combine(_dir, "list-general-user.txt"), ["domain.example.abc"]);
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private string[] Read(string name) => File.ReadAllLines(Path.Combine(_dir, name));

    [Fact]
    public void Steam_moves_from_exclusions_to_zapret_and_back()
    {
        ZapretManager.ApplySteam(_dir, viaZapret: true);

        Assert.Equal(["pusher.com", "twitch.tv", "nvidia.com"], Read("list-exclude.txt"));
        Assert.Contains("steampowered.com", Read("list-general-user.txt"));
        Assert.Contains("steamserver.net", Read("list-general-user.txt"));
        Assert.Equal("domain.example.abc", Read("list-general-user.txt")[0]);

        // Повторно — ничего не дублируется
        ZapretManager.ApplySteam(_dir, viaZapret: true);
        Assert.Single(Read("list-general-user.txt"), l => l == "steampowered.com");

        ZapretManager.ApplySteam(_dir, viaZapret: false);

        Assert.Equal(["domain.example.abc"], Read("list-general-user.txt"));
        Assert.All(ZapretManager.SteamExcluded, d => Assert.Contains(d, Read("list-exclude.txt")));
        Assert.Contains("nvidia.com", Read("list-exclude.txt"));
    }

    [Fact]
    public void By_default_nothing_is_rewritten()
    {
        var before = File.GetLastWriteTimeUtc(Path.Combine(_dir, "list-exclude.txt"));
        ZapretManager.ApplySteam(_dir, viaZapret: false);
        Assert.Equal(before, File.GetLastWriteTimeUtc(Path.Combine(_dir, "list-exclude.txt")));
    }
}
