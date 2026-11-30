using System.Text.RegularExpressions;

namespace ZapretPro.Core.Zapret;

/// <summary>
/// Склейка двух альтов: YouTube от одного, всё остальное (Discord, сайты из списков, игры) — от другого.
/// Нужна, когда ни один альт не открывает YouTube и Discord сразу, а по отдельности — открывают.
/// <para>
/// Альты Flowseal состоят из профилей, разделённых --new; winws берёт первый подходящий профиль.
/// YouTube всегда в своих профилях — с list-google.txt (у zapret 2 ещё googlevideo.com). Берём альт для
/// Discord целиком и на место его YouTube-профилей ставим YouTube-профили второго альта. Из первого куска
/// (общие настройки) берём объединение портов перехвата, а у zapret 2 — ещё Lua-скрипты и приманки,
/// без которых YouTube-профиль второго альта не заработает.
/// </para>
/// Склеиваются только альты одного движка: winws и winws2 вместе не работают.
/// </summary>
public static class StrategyCombiner
{
    public const string Separator = " + ";

    // Общие настройки, которые бывают только в первом куске
    private static readonly string[] PortOptions = ["--wf-tcp", "--wf-udp", "--wf-tcp-out", "--wf-udp-out"];
    private static readonly string[] RepeatableGlobals = ["--lua-init", "--blob"];
    private static readonly string[] SingleGlobals = ["--wf-tcp-empty", "--ipcache-hostname", "--ipcache-lifetime"];

    public static string IdOf(Strategy youtube, Strategy discord) => youtube.Id + Separator + discord.Id;

    /// <summary>Null — эти два альта не склеить (разные движки, нет отдельного профиля YouTube).</summary>
    public static Strategy? Combine(Strategy youtube, Strategy discord)
    {
        if (youtube.Id == discord.Id || youtube.IsWinws2 != discord.IsWinws2)
            return null;

        var yt = Segments(youtube.Args);
        var dc = Segments(discord.Args);
        // В первом куске общие настройки: если YouTube там, отдельно его не вынуть
        if (IsYouTube(yt[0]) || IsYouTube(dc[0]))
            return null;
        var ytProfiles = yt.Skip(1).Where(IsYouTube).ToList();
        var first = dc.FindIndex(IsYouTube);
        if (ytProfiles.Count == 0 || first < 0)
            return null;

        var result = new List<List<string>> { MergeHeader(dc[0], yt[0]) };
        for (var i = 1; i < dc.Count; i++)
        {
            if (!IsYouTube(dc[i]))
                result.Add(dc[i]);
            else if (i == first)
                result.AddRange(ytProfiles);
        }
        var args = string.Join(" --new ", result.Select(s => string.Join(' ', s)));
        return new Strategy(IdOf(youtube, discord), args, discord.Engine);
    }

    /// <summary>Разобрать id склейки на два альта из списка.</summary>
    public static (Strategy YouTube, Strategy Discord)? Parse(string id, IReadOnlyList<Strategy> strategies)
    {
        for (var at = id.IndexOf(Separator, StringComparison.Ordinal); at > 0; at = id.IndexOf(Separator, at + 1, StringComparison.Ordinal))
        {
            var youtube = strategies.FirstOrDefault(s => s.Id == id[..at]);
            var discord = strategies.FirstOrDefault(s => s.Id == id[(at + Separator.Length)..]);
            if (youtube is not null && discord is not null)
                return (youtube, discord);
        }
        return null;
    }

    internal static List<List<string>> Segments(string args)
    {
        var segments = new List<List<string>> { new() };
        foreach (Match token in Regex.Matches(args, "(?:[^\\s\"]|\"[^\"]*\")+"))
        {
            if (token.Value == "--new")
                segments.Add([]);
            else
                segments[^1].Add(token.Value);
        }
        return segments;
    }

    internal static bool IsYouTube(List<string> segment) =>
        segment.Any(t => t.Contains("list-google.txt", StringComparison.OrdinalIgnoreCase)
                         || t.Contains("googlevideo.com", StringComparison.OrdinalIgnoreCase));

    private static string Name(string token)
    {
        var eq = token.IndexOf('=');
        return eq < 0 ? token : token[..eq];
    }

    private static List<string> MergeHeader(List<string> target, List<string> donor)
    {
        var result = new List<string>(target);

        // Порты перехвата: объединение, иначе winws не увидит соединения YouTube-профиля второго альта
        foreach (var option in PortOptions)
        {
            var mine = result.FindIndex(t => Name(t) == option);
            var theirs = donor.FirstOrDefault(t => Name(t) == option);
            if (mine < 0 || theirs is null)
                continue;
            var ports = result[mine][(option.Length + 1)..].Split(',').ToList();
            ports.AddRange(theirs[(option.Length + 1)..].Split(',').Where(p => !ports.Contains(p)));
            result[mine] = option + "=" + string.Join(',', ports);
        }

        // Lua-скрипты, приманки и прочее общее (zapret 2) — до первого профиля
        var extra = donor.Where(t =>
            RepeatableGlobals.Contains(Name(t)) && !result.Contains(t)
            || SingleGlobals.Contains(Name(t)) && !result.Any(r => Name(r) == Name(t))).ToList();
        if (extra.Count > 0)
        {
            var at = result.FindIndex(t => Name(t) == "--template");
            result.InsertRange(at < 0 ? result.Count : at, extra);
        }
        return result;
    }
}
