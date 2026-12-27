using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ZapretPro.Core.Infrastructure;
using ZapretPro.Core.Zapret;

namespace ZapretPro.Core.Tests;

public sealed class ZapretFilesTests : IDisposable
{
    private static readonly string StrategiesPath = Path.Combine(AppContext.BaseDirectory, "data", "strategies.json");

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "OdnaKnopkaTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void Bundled_strategies_are_valid()
    {
        var file = StrategyFile.Load(StrategiesPath);

        Assert.StartsWith("Flowseal/zapret-discord-youtube", file.Source);
        Assert.True(file.Strategies.Count >= 10);
        Assert.Equal("general", file.Strategies[0].Id);
        Assert.All(file.Strategies, s =>
        {
            Assert.DoesNotMatch("%[^%\\s]+%", s.Args);
            // «^» — экранирование cmd, winws его не понимает («could not read ^!»)
            Assert.DoesNotContain("^", s.Args);
            Assert.Contains("{lists}list-general.txt", s.Args);
            Assert.Contains("{lists}list-exclude.txt", s.Args);
            // Lua-скрипты есть только у zapret 2
            Assert.Equal(s.IsWinws2, s.Args.Contains("{lua}"));
            Assert.Equal(s.IsWinws2, s.Id.StartsWith("2.0 "));
        });
    }

    [Fact]
    public void Zapret2_strategies_come_after_old_ones_and_youtube_ws_modes_are_last()
    {
        var strategies = StrategyFile.Load(StrategiesPath).Strategies;

        // Старые альты 1.10.4 — первыми: у кого они работают, для тех ничего не меняется
        var firstV2 = strategies.FindIndex(s => s.IsWinws2);
        Assert.True(firstV2 > 0);
        Assert.All(strategies.Skip(firstV2), s => Assert.True(s.IsWinws2, s.Id));
        Assert.Contains(strategies, s => s.Id == "2.0 ALT9");
        // В 2.0.0 «YouTube WS» — режим поверх альтов: по умолчанию (ws-disorder) он во всех альтах 2.0,
        // другие режимы — только у general и в самом конце
        Assert.DoesNotContain(strategies, s => s.Id.Contains("YouTube WS2"));
        Assert.All(strategies.Where(s => s.IsWinws2).SkipLast(1), s => Assert.Contains("--name=GooglevideoWS", s.Args));
        Assert.Equal(["2.0 general (YouTube ws-fake)", "2.0 general (YouTube ws-disorder2)", "2.0 general (без YouTube WS)"],
            strategies.TakeLast(3).Select(s => s.Id));
        Assert.DoesNotContain("GooglevideoWS", strategies[^1].Args);
        Assert.Contains("wssize-retry.lua", strategies.Single(s => s.Id == "2.0 ALT9").Args);
    }

    [Fact]
    public void Bundled_strategies_only_reference_files_that_exist_in_the_release()
    {
        var release = FindUp("third_party", "zapret");
        if (release is null)
            return; // tools\fetch-deps.ps1 ещё не запускали

        var release2 = Path.Combine(Path.GetDirectoryName(release)!, "zapret2");
        foreach (var strategy in StrategyFile.Load(StrategiesPath).Strategies)
        {
            var dir = strategy.IsWinws2 ? release2 : release;
            var args = strategy.BuildArguments(Path.Combine(dir, "bin"), Path.Combine(dir, "lists"), Path.Combine(dir, "lua"));
            foreach (Match m in Regex.Matches(args, "\"([^\"]+)\""))
            {
                var path = m.Groups[1].Value;
                if (!Path.IsPathRooted(path))
                    continue; // --name="Domain Quic" у zapret 2 — название, а не файл
                if (path.EndsWith("-user.txt"))
                    continue; // создаёт ZapretManager при запуске
                Assert.True(File.Exists(path), $"{strategy.Id}: нет файла {path}");
            }
        }
    }

    [Fact]
    public void BuildArguments_substitutes_folders_with_trailing_slash()
    {
        var strategy = new Strategy("x", "--a=\"{bin}f.bin\" --b=\"{lists}l.txt\"");

        Assert.Equal(@"--a=""C:\Program Files\O\bin\f.bin"" --b=""C:\Program Files\O\lists\l.txt""",
            strategy.BuildArguments(@"C:\Program Files\O\bin", @"C:\Program Files\O\lists\"));
    }

    [Fact]
    public void BuildArguments_substitutes_lua_folder()
    {
        var strategy = new Strategy("x", "--lua-init=@\"{lua}blobs.lua\" --hostlist=\"{lists}l.txt\"", Strategy.Winws2);

        Assert.Equal(@"--lua-init=@""C:\O\v2\lua\blobs.lua"" --hostlist=""C:\O\v2\lists\l.txt""",
            strategy.BuildArguments(@"C:\O\v2\bin", @"C:\O\v2\lists", @"C:\O\v2\lua"));
    }

    [Fact]
    public void StrategyFile_reads_engine_and_rejects_unknown_one()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "s.json");

        File.WriteAllText(path, """{"strategies": [{"id":"a","args":"x"},{"id":"b","args":"y","engine":"winws2"}]}""");
        var file = StrategyFile.Load(path);
        Assert.False(file.Strategies[0].IsWinws2);
        Assert.True(file.Strategies[1].IsWinws2);

        File.WriteAllText(path, """{"strategies": [{"id":"a","args":"x","engine":"winws3"}]}""");
        Assert.Throws<InvalidDataException>(() => StrategyFile.Load(path));
    }

    [Fact]
    public void ZapretManager_runs_each_engine_from_its_own_folder()
    {
        var zapret = new ZapretManager(@"C:\FiolKid\zapret");

        var old = zapret.Layout(new Strategy("a", "x"));
        Assert.Equal(@"C:\FiolKid\zapret\bin\winws.exe", old.Exe);
        Assert.Equal(@"C:\FiolKid\zapret\lists", old.Lists);
        Assert.Null(old.Lua);

        var v2 = zapret.Layout(new Strategy("b", "y", Strategy.Winws2));
        Assert.Equal(@"C:\FiolKid\zapret\v2\bin\winws2.exe", v2.Exe);
        Assert.Equal(@"C:\FiolKid\zapret\v2\bin", v2.Bin);
        Assert.Equal(@"C:\FiolKid\zapret\v2\lists", v2.Lists);
        Assert.Equal(@"C:\FiolKid\zapret\v2\lua", v2.Lua);
    }

    [Fact]
    public void StrategyFile_rejects_empty_and_duplicate_lists()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "s.json");

        File.WriteAllText(path, """{"strategies": []}""");
        Assert.Throws<InvalidDataException>(() => StrategyFile.Load(path));

        File.WriteAllText(path, """{"strategies": [{"id":"a","args":"x"},{"id":"a","args":"y"}]}""");
        Assert.Throws<InvalidDataException>(() => StrategyFile.Load(path));

        File.WriteAllText(path, "не json");
        Assert.Throws<InvalidDataException>(() => StrategyFile.Load(path));
    }

    [Fact]
    public async Task ZapretManager_reports_missing_winws()
    {
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(_dir).FullName, "strategies.json"),
            """{"strategies": [{"id":"a","args":"x"}]}""");
        var zapret = new ZapretManager(_dir);

        Assert.False(await zapret.StartAsync(zapret.Strategies[0], default));
        Assert.Contains("winws.exe", zapret.LastError);
        Assert.False(zapret.IsRunning);
    }

    [Fact]
    public async Task ZapretManager_reports_missing_winws2()
    {
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(_dir).FullName, "strategies.json"),
            """{"strategies": [{"id":"a","args":"x","engine":"winws2"}]}""");
        var zapret = new ZapretManager(_dir);

        Assert.False(await zapret.StartAsync(zapret.Strategies[0], default));
        Assert.Contains(Path.Combine("v2", "bin", "winws2.exe"), zapret.LastError);
        Assert.False(zapret.DriverBroken);
    }

    [Fact]
    public void Telegram_link_uses_dd_secret_on_localhost()
    {
        var secret = TelegramProxy.NewSecret();
        var proxy = new TelegramProxy(_dir, secret);

        Assert.Matches("^[0-9a-f]{32}$", secret);
        Assert.Equal($"tg://proxy?server=127.0.0.1&port=1443&secret=dd{secret}", proxy.ProxyLink);
        Assert.NotEqual(secret, TelegramProxy.NewSecret());
    }

    [Theory]
    [InlineData("short")]
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    public void Telegram_rejects_bad_secret(string secret)
    {
        Assert.Throws<ArgumentException>(() => new TelegramProxy(_dir, secret));
    }

    [Fact]
    public void Telegram_config_enables_portable_mode_without_popups_and_update_checks()
    {
        var secret = TelegramProxy.NewSecret();
        new TelegramProxy(_dir, secret).WriteConfig();

        var data = Path.Combine(_dir, "TgWsProxy_data");
        var config = JsonNode.Parse(File.ReadAllText(Path.Combine(data, "config.json")))!;
        Assert.Equal(secret, (string?)config["secret"]);
        Assert.Equal(1443, (int?)config["port"]);
        Assert.Equal("127.0.0.1", (string?)config["host"]);
        Assert.False((bool?)config["check_updates"]);
        Assert.False((bool?)config["autostart"]);
        Assert.True(File.Exists(Path.Combine(data, ".first_run_done_mtproto")));
        Assert.True(File.Exists(Path.Combine(data, ".ipv6_warned")));
    }

    [Fact]
    public async Task Telegram_port_check_sees_listening_socket()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;

        Assert.True(await TelegramProxy.IsPortOpenAsync(default, port));
        listener.Stop();
        Assert.False(await TelegramProxy.IsPortOpenAsync(default, port));
    }

    [Fact]
    public async Task Telegram_clients_are_found_by_their_connection_to_the_proxy_port()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            Assert.Empty(TelegramClients.ConnectedTo(port, includeSelf: true));

            using var client = new System.Net.Sockets.TcpClient();
            await client.ConnectAsync(System.Net.IPAddress.Loopback, port);
            using var accepted = await listener.AcceptTcpClientAsync();

            var name = System.Diagnostics.Process.GetCurrentProcess().ProcessName;
            Assert.Equal([name], TelegramClients.ConnectedTo(port, includeSelf: true));
            Assert.Empty(TelegramClients.ConnectedTo(port)); // себя не считаем
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public void Settings_survive_reload_and_corruption()
    {
        var path = Path.Combine(_dir, "settings.json");
        var store = new SettingsStore(path);

        store.Update(s => s.LastStrategyId = "ALT3");
        Assert.Equal("ALT3", new SettingsStore(path).Load().LastStrategyId);

        File.WriteAllText(path, "{битый");
        Assert.Null(store.Load().LastStrategyId);
        store.Update(s => s.TelegramSecret = "x");
        Assert.Equal("x", store.Load().TelegramSecret);
    }

    private static string? FindUp(params string[] relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine([dir.FullName, .. relative]);
            if (Directory.Exists(candidate))
                return candidate;
        }
        return null;
    }
}
