using System.Text.Json;
using System.Text.Json.Serialization;

namespace ZapretPro.Core.Zapret;

/// <summary>
/// Стратегия обхода — набор аргументов winws. В <see cref="Args"/> пути заданы
/// шаблонами {bin}, {lists} и {lua}, чтобы файл не зависел от папки установки.
/// <see cref="Engine"/>: null — winws (zapret 1), <see cref="Winws2"/> — winws2 (zapret 2, стратегии на Lua).
/// </summary>
public sealed record Strategy(string Id, string Args, string? Engine = null)
{
    public const string Winws2 = "winws2";

    [JsonIgnore]
    public bool IsWinws2 => string.Equals(Engine, Winws2, StringComparison.OrdinalIgnoreCase);

    public string BuildArguments(string binDir, string listsDir, string? luaDir = null) => Args
        .Replace("{bin}", WithTrailingSlash(binDir))
        .Replace("{lists}", WithTrailingSlash(listsDir))
        .Replace("{lua}", luaDir is null ? "{lua}" : WithTrailingSlash(luaDir));

    private static string WithTrailingSlash(string dir) =>
        dir.EndsWith(Path.DirectorySeparatorChar) ? dir : dir + Path.DirectorySeparatorChar;
}

/// <summary>strategies.json: генерируется tools\import-strategies.ps1 из стратегий Flowseal, обновляется без пересборки.</summary>
public sealed class StrategyFile
{
    [JsonPropertyName("source")]
    public string? Source { get; init; }

    [JsonPropertyName("strategies")]
    public List<Strategy> Strategies { get; init; } = [];

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public static StrategyFile Load(string path)
    {
        StrategyFile? file;
        try
        {
            file = JsonSerializer.Deserialize<StrategyFile>(File.ReadAllText(path), Json);
        }
        catch (Exception e) when (e is JsonException or IOException)
        {
            throw new InvalidDataException($"Не удалось прочитать список способов обхода {path}: {e.Message}", e);
        }

        var strategies = file?.Strategies.Where(s => !string.IsNullOrWhiteSpace(s.Id) && !string.IsNullOrWhiteSpace(s.Args)).ToList();
        if (strategies is null || strategies.Count == 0)
            throw new InvalidDataException($"В {path} нет ни одной стратегии.");

        var unknown = strategies.FirstOrDefault(s => s.Engine is not null && !s.IsWinws2);
        if (unknown is not null)
            throw new InvalidDataException($"В {path} у стратегии «{unknown.Id}» незнакомый движок «{unknown.Engine}».");

        var duplicate = strategies.GroupBy(s => s.Id).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new InvalidDataException($"В {path} стратегия «{duplicate.Key}» встречается дважды.");

        return new StrategyFile { Source = file!.Source, Strategies = strategies };
    }
}
