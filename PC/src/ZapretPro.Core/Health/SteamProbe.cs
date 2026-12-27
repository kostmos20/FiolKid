namespace ZapretPro.Core.Health;

/// <summary>
/// Steam в списке исключений zapret: у большинства он открывается напрямую, и трогать его незачем. С декабря 2026
/// у части людей (Ростелеком) Steam напрямую не грузится — тогда его надо пустить через zapret. Проверяем напрямую,
/// мимо VPN: пока Steam в исключениях, zapret его не трогает, так что это и есть «как без программы».
/// </summary>
public static class SteamProbe
{
    private static readonly string[] Urls = ["https://store.steampowered.com/", "https://steamcommunity.com/"];
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Null — Steam открывается (хоть один из сайтов). Иначе — что пошло не так. <c>InternetOk</c> false — нет
    /// интернета вообще, тогда Steam тут ни при чём.
    /// </summary>
    public static async Task<(string? Problem, bool InternetOk)> CheckAsync(CancellationToken ct)
    {
        using var http = new HttpClient(DirectNet.Handler(Timeout)) { Timeout = Timeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
        var results = await Task.WhenAll(Urls.Select(u => HealthChecker.OpenAsync(http, u, ct)));
        if (results.Any(r => r is null))
            return (null, true);
        var control = await HealthChecker.OpenAsync(http, "https://ya.ru/", ct, readBody: false);
        return (string.Join("; ", Urls.Zip(results, (u, r) => $"{new Uri(u).Host}: {r}")), control is null);
    }
}
