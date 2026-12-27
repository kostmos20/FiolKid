using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace ZapretPro.Core.Health;

/// <summary>
/// Настоящий видеосервер YouTube (rrN---sn-xxxx.googlevideo.com), с которого у этого человека грузятся ролики.
/// Провайдеры режут именно их, а youtube.com, превью и redirector.googlevideo.com при этом открываются —
/// альт выглядит рабочим, а видео не идёт. Адрес берём со страницы ролика, как его берёт браузер, и запоминаем
/// на несколько часов: страница большая, и с неработающим альтом она не откроется.
/// </summary>
public static partial class YouTubeVideoServer
{
    // «Me at the zoo» — первый ролик YouTube, никуда не денется
    private const string WatchUrl = "https://www.youtube.com/watch?v=jNQXAC9IVRw";
    private const int MaxPage = 3_000_000;
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(6);
    private static readonly TimeSpan PageTimeout = TimeSpan.FromSeconds(6);

    private static readonly object Sync = new();
    private static string? _host;
    private static DateTime _foundAt;
    private static DateTime _triedAt;

    /// <summary>Адрес проверки: видеосервер отвечает на /generate_204 пустым ответом.</summary>
    public static string ProbeUrl(string host) => $"https://{host}/generate_204";

    /// <summary>Последний найденный видеосервер (может быть null — ещё не нашли).</summary>
    public static string? Known
    {
        get
        {
            lock (Sync)
                return _host;
        }
    }

    /// <summary>
    /// Видеосервер: запомненный, если свежий, иначе — со страницы ролика напрямую, мимо туннеля.
    /// Не нашли — прошлый (или null): проверка YouTube тогда обходится без него.
    /// </summary>
    public static async Task<string?> FindAsync(CancellationToken ct)
    {
        lock (Sync)
        {
            // Страница не открылась — не дёргаем её на каждой проверке, пробуем раз в пару минут
            if (_host is not null && DateTime.UtcNow - _foundAt < Lifetime || DateTime.UtcNow - _triedAt < TimeSpan.FromMinutes(2))
                return _host;
            _triedAt = DateTime.UtcNow;
        }

        // Вся загрузка страницы целиком: после заголовков Timeout у HttpClient не действует
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(PageTimeout * 2);
        try
        {
            using var handler = DirectNet.Handler(PageTimeout);
            handler.AutomaticDecompression = DecompressionMethods.All;
            using var http = new HttpClient(handler) { Timeout = PageTimeout };
            using var request = new HttpRequestMessage(HttpMethod.Get, WatchUrl);
            request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36");
            request.Headers.AcceptLanguage.ParseAdd("ru-RU,ru;q=0.9");
            // Без согласия на cookie в Европе YouTube отдаёт страницу-заглушку вместо ролика
            request.Headers.Add("Cookie", "SOCS=CAI");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            await using var body = await response.Content.ReadAsStreamAsync(limit.Token);
            using var reader = new StreamReader(body, Encoding.UTF8);
            var buffer = new char[64 * 1024];
            var page = new StringBuilder();
            int read;
            while (page.Length < MaxPage && (read = await reader.ReadAsync(buffer, limit.Token)) > 0)
            {
                page.Append(buffer, 0, read);
                // Адрес встречается в первой трети страницы — дальше не качаем
                if (Parse(page.ToString(Math.Max(0, page.Length - read - 100), Math.Min(page.Length, read + 100))) is { } found)
                {
                    lock (Sync)
                    {
                        _host = found;
                        _foundAt = DateTime.UtcNow;
                    }
                    return found;
                }
            }
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
        }
        lock (Sync)
            return _host;
    }

    /// <summary>Первый видеосервер на странице ролика.</summary>
    public static string? Parse(string page)
    {
        var match = HostPattern().Match(page);
        return match.Success ? match.Value.ToLowerInvariant() : null;
    }

    [GeneratedRegex(@"rr\d{1,2}---sn-[a-z0-9-]{4,30}\.googlevideo\.com", RegexOptions.IgnoreCase)]
    private static partial Regex HostPattern();
}
