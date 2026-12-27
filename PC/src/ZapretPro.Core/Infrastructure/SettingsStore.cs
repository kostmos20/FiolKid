using System.Text.Json;

namespace ZapretPro.Core.Infrastructure;

public sealed class AppSettings
{
    /// <summary>Последняя стратегия zapret, при которой всё открывалось.</summary>
    public string? LastStrategyId { get; set; }

    /// <summary>
    /// Секрет локального прокси Telegram. Создаётся один раз: Telegram Desktop
    /// запоминает ссылку с ним, и смена секрета отключила бы Telegram.
    /// </summary>
    public string? TelegramSecret { get; set; }

    /// <summary>Была ли программа включена, когда её закрыли: при следующем запуске включится сама.</summary>
    public bool Enabled { get; set; }

    /// <summary>Какой способ VPN оказался быстрее, если вставлено несколько (имя профиля).</summary>
    public string? PreferredVpn { get; set; }

    /// <summary>Как выбирать способ обхода zapret (альт): см. <see cref="StrategyModes"/>. Null — «самый быстрый».</summary>
    public string? StrategyMode { get; set; }

    /// <summary>Режим с учётом умолчания: человек просил, чтобы программа сама брала самый быстрый альт.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string EffectiveStrategyMode => StrategyMode ?? StrategyModes.Fastest;

    /// <summary>Альт, выбранный вручную (режим «manual»).</summary>
    public string? ManualStrategyId { get; set; }

    /// <summary>Последний замер скорости альтов: когда и что показал каждый.</summary>
    public DateTimeOffset? StrategyBenchmarkAt { get; set; }
    public List<StrategyBenchmarkEntry>? StrategyBenchmark { get; set; }

    /// <summary>Подписка: выбирать сервер замером скорости (true, по умолчанию) или брать выбранный вручную.</summary>
    public bool? ServerAutoSelect { get; set; }

    /// <summary>Сервер подписки, выбранный вручную, — по отпечатку <c>ProxyServer.Key</c> (без адреса и пароля).</summary>
    public string? ManualServerKey { get; set; }

    /// <summary>Новогоднее оформление: снег, гирлянда, таймер. Null — включено.</summary>
    public bool? NewYearTheme { get; set; }

    /// <summary>Последний замер серверов подписки (без адресов и паролей).</summary>
    public DateTimeOffset? ServerBenchmarkAt { get; set; }
    public List<Vpn.ServerScore>? ServerBenchmark { get; set; }

    /// <summary>
    /// Steam напрямую не открывался — пускаем его через zapret (убран из исключений). По умолчанию нет: у большинства
    /// Steam открывается и так, а zapret мог бы ему помешать.
    /// </summary>
    public bool SteamViaZapret { get; set; }

    /// <summary>
    /// Какие части включены тумблерами на главной (<c>WatchdogParts</c>: 1 — YouTube и Discord, 2 — Telegram,
    /// 4 — VPN). Null — все.
    /// </summary>
    public int? EnabledParts { get; set; }

    /// <summary>Игровой режим: пока идёт любая игра, ничего не переключать. По умолчанию выключен.</summary>
    public bool GameMode { get; set; }

    /// <summary>Игры, которые идут через VPN (экран «Игры»).</summary>
    public List<Games.GameEntry>? Games { get; set; }
}

public static class StrategyModes
{
    /// <summary>Перебор по порядку, оставляем первый, при котором всё открылось (как было всегда).</summary>
    public const string FirstWorking = "auto";
    /// <summary>Замеряем все альты и берём самый быстрый из рабочих.</summary>
    public const string Fastest = "fastest";
    /// <summary>Только выбранный человеком альт, без перебора.</summary>
    public const string Manual = "manual";
}

public sealed record StrategyBenchmarkEntry(string Id, int Ok, int Total, double Milliseconds);

/// <summary>Настройки в JSON-файле. Битый или отсутствующий файл — просто настройки по умолчанию.</summary>
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly string _path;
    private readonly object _lock = new();

    public SettingsStore() : this(Path.Combine(AppPaths.DataDir, "settings.json"))
    {
    }

    public SettingsStore(string path)
    {
        _path = path;
    }

    private string BackupPath => _path + ".bak";

    public AppSettings Load()
    {
        lock (_lock)
            return LoadCore().Settings;
    }

    /// <summary>
    /// Настройки из файла, а если он не читается — из копии .bak. <c>Readable</c> false — не прочитался ни тот,
    /// ни другой, хотя файл есть: поверх такого писать нельзя, иначе пропали бы ключ прокси Telegram, игры и альт.
    /// </summary>
    private (AppSettings Settings, bool Readable, bool FromMain) LoadCore()
    {
        if (!File.Exists(_path) && !File.Exists(BackupPath))
            return (new AppSettings(), true, false);
        foreach (var path in new[] { _path, BackupPath })
        {
            // Файл бывает на мгновение занят антивирусом — пару попыток
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    if (!File.Exists(path))
                        break;
                    if (JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path)) is { } settings)
                        return (settings, true, path == _path);
                    break;
                }
                catch (JsonException)
                {
                    break;
                }
                catch (IOException)
                {
                    Thread.Sleep(50);
                }
            }
        }
        return (new AppSettings(), false, false);
    }

    public void Update(Action<AppSettings> change)
    {
        lock (_lock)
        {
            var (settings, readable, fromMain) = LoadCore();
            if (!readable)
            {
                // Ни файл, ни копия не прочитались. Битый файл сохраняем рядом, чтобы было что разобрать
                try
                {
                    if (File.Exists(_path))
                        File.Copy(_path, _path + ".broken", overwrite: true);
                }
                catch (IOException)
                {
                    return; // занят — не затираем настройки значениями по умолчанию
                }
            }
            change(settings);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(settings, Json));
                file.Write(bytes);
                // На диск, а не в кэш: при пропаже света после Move иначе мог остаться пустой файл
                file.Flush(flushToDisk: true);
            }
            // Прежний файл — в .bak. Он не прочитался (взяли из .bak) — копию не трогаем, хорошая там
            if (File.Exists(_path) && fromMain)
                File.Replace(temp, _path, BackupPath, ignoreMetadataErrors: true);
            else
                File.Move(temp, _path, overwrite: true);
        }
    }
}
