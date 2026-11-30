using ZapretPro.Core.Health;

namespace ZapretPro.Core.Tests;

public sealed class YouTubeVideoServerTests
{
    [Fact]
    public void Video_server_is_found_in_watch_page()
    {
        // Так адрес выглядит в странице ролика: внутри JSON, со слэшами-экранами
        const string page = "...\"url\":\"https:\\/\\/rr2---sn-pq3oxu-3p8s.googlevideo.com\\/videoplayback?expire=1\"...";

        Assert.Equal("rr2---sn-pq3oxu-3p8s.googlevideo.com", YouTubeVideoServer.Parse(page));
        Assert.Equal("https://rr2---sn-pq3oxu-3p8s.googlevideo.com/generate_204",
            YouTubeVideoServer.ProbeUrl("rr2---sn-pq3oxu-3p8s.googlevideo.com"));
    }

    [Theory]
    [InlineData("https://redirector.googlevideo.com/")]
    [InlineData("<html>consent</html>")]
    public void Page_without_video_server_gives_nothing(string page)
    {
        Assert.Null(YouTubeVideoServer.Parse(page));
    }
}
