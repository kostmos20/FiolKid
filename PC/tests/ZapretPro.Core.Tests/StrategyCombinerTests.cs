using ZapretPro.Core.Zapret;

namespace ZapretPro.Core.Tests;

public sealed class StrategyCombinerTests
{
    private static readonly string StrategiesPath = Path.Combine(AppContext.BaseDirectory, "data", "strategies.json");

    [Fact]
    public void Youtube_profiles_come_from_one_alt_everything_else_from_the_other()
    {
        var youtube = new Strategy("Y", "--wf-tcp=80,443 --wf-udp=443 --filter-udp=443 --hostlist=\"{lists}list-general.txt\" --q=Y --new " +
                                       "--filter-tcp=443 --hostlist=\"{lists}list-google.txt\" --d=Y --new --filter-tcp=80,443 --d=Y-general");
        var discord = new Strategy("D", "--wf-tcp=80,443,2053 --wf-udp=443,50000-50100 --filter-udp=443 --q=D --new " +
                                        "--filter-udp=50000-50100 --d=D-voice --new --filter-tcp=443 --hostlist=\"{lists}list-google.txt\" --d=D --new " +
                                        "--filter-tcp=80,443 --d=D-general");

        var combo = StrategyCombiner.Combine(youtube, discord)!;

        Assert.Equal("Y + D", combo.Id);
        Assert.Equal("--wf-tcp=80,443,2053 --wf-udp=443,50000-50100 --filter-udp=443 --q=D --new " +
                     "--filter-udp=50000-50100 --d=D-voice --new --filter-tcp=443 --hostlist=\"{lists}list-google.txt\" --d=Y --new " +
                     "--filter-tcp=80,443 --d=D-general", combo.Args);
    }

    [Fact]
    public void Zapret2_glue_brings_lua_scripts_blobs_and_ports_of_the_youtube_alt()
    {
        var youtube = new Strategy("Y", "--wf-tcp-out=443,8443 --wf-tcp-empty=1 --blob=zero4:0x00000000 --lua-init=@\"{lua}a.lua\" " +
                                       "--lua-init=@\"{lua}ws.lua\" --template=i --x --new --name=\"Googlevideo\" --hostlist-domains=googlevideo.com " +
                                       "--lua-desync=wssize --new --name=\"Youtube\" --hostlist=\"{lists}list-google.txt\" --d=Y", Strategy.Winws2);
        var discord = new Strategy("D", "--wf-tcp-out=443 --lua-init=@\"{lua}a.lua\" --template=i --x --new --name=\"Youtube\" " +
                                        "--hostlist=\"{lists}list-google.txt\" --d=D --new --name=\"Discord\" --d=D", Strategy.Winws2);

        var combo = StrategyCombiner.Combine(youtube, discord)!;

        Assert.True(combo.IsWinws2);
        Assert.Equal("--wf-tcp-out=443,8443 --lua-init=@\"{lua}a.lua\" --wf-tcp-empty=1 --blob=zero4:0x00000000 --lua-init=@\"{lua}ws.lua\" " +
                     "--template=i --x --new --name=\"Googlevideo\" --hostlist-domains=googlevideo.com --lua-desync=wssize --new " +
                     "--name=\"Youtube\" --hostlist=\"{lists}list-google.txt\" --d=Y --new --name=\"Discord\" --d=D", combo.Args);
    }

    [Fact]
    public void Different_engines_and_alts_without_youtube_profile_are_not_glued()
    {
        var old = new Strategy("A", "--wf-tcp=443 --q --new --hostlist=\"{lists}list-google.txt\" --d");
        var v2 = new Strategy("B", "--wf-tcp-out=443 --q --new --hostlist=\"{lists}list-google.txt\" --d", Strategy.Winws2);
        var noYoutube = new Strategy("C", "--wf-tcp=443 --q --new --d");

        Assert.Null(StrategyCombiner.Combine(old, v2));
        Assert.Null(StrategyCombiner.Combine(old, noYoutube));
        Assert.Null(StrategyCombiner.Combine(noYoutube, old));
        Assert.Null(StrategyCombiner.Combine(old, old));
    }

    [Fact]
    public void Glued_id_is_parsed_back_even_with_spaces_in_names()
    {
        var a = new Strategy("FAKE TLS AUTO ALT", "x");
        var b = new Strategy("2.0 SIMPLE FAKE", "y");

        var parsed = StrategyCombiner.Parse("FAKE TLS AUTO ALT + 2.0 SIMPLE FAKE", [a, b]);

        Assert.Equal((a, b), parsed);
        Assert.Null(StrategyCombiner.Parse("ALT + ALT2", [a, b]));
    }

    [Fact]
    public void Real_alts_of_one_engine_glue_into_one_youtube_section()
    {
        var strategies = StrategyFile.Load(StrategiesPath).Strategies;
        foreach (var (y, d) in new[] { ("ALT9", "general"), ("2.0 general (YouTube ws-fake)", "2.0 ALT"), ("2.0 ALT", "2.0 ALT9") })
        {
            var youtube = strategies.Single(s => s.Id == y);
            var discord = strategies.Single(s => s.Id == d);
            var combo = StrategyCombiner.Combine(youtube, discord);

            Assert.NotNull(combo);
            var segments = StrategyCombiner.Segments(combo.Args);
            var ytSegments = StrategyCombiner.Segments(youtube.Args).Where(StrategyCombiner.IsYouTube).ToList();
            Assert.Equal(ytSegments, segments.Where(StrategyCombiner.IsYouTube).ToList());
            // Всё, что не YouTube, — от второго альта и в том же порядке
            Assert.Equal(StrategyCombiner.Segments(discord.Args).Skip(1).Where(s => !StrategyCombiner.IsYouTube(s)),
                segments.Skip(1).Where(s => !StrategyCombiner.IsYouTube(s)));
        }

        // winws и winws2 не склеиваются
        Assert.Null(StrategyCombiner.Combine(strategies.Single(s => s.Id == "ALT9"), strategies.Single(s => s.Id == "2.0 ALT")));
    }
}
