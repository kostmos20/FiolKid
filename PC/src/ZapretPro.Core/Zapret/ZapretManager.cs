using System.Diagnostics;
using ZapretPro.Core.Infrastructure;

namespace ZapretPro.Core.Zapret;

/// <summary>То, что нужно <see cref="Health.Watchdog"/> от zapret. Отдельно — чтобы проверять перебор стратегий без WinDivert.</summary>
public interface IZapretRunner
{
    IReadOnlyList<Strategy> Strategies { get; }
    bool IsRunning { get; }
    string? LastError { get; }
    Task<bool> StartAsync(Strategy strategy, CancellationToken ct);
    void Stop();

    /// <summary>
    /// winws упал на открытии драйвера WinDivert. Тогда дело не в стратегии, и перебирать остальные
    /// бессмысленно: они упадут так же.
    /// </summary>
    bool DriverBroken { get; }

    /// <summary>
    /// При <see cref="DriverBroken"/>: поможет ли перезагрузка. Нет — если файлы драйвера удалил антивирус
    /// или Windows не принимает драйвер: перезагружаться по кругу бесполезно, надо делать то, что в ошибке.
    /// </summary>
    bool RebootHelps => DriverBroken;
}

/// <summary>
/// Запускает и останавливает winws.exe (zapret + драйвер WinDivert) с выбранной стратегией.
/// Ожидаемая раскладка папки: bin\ (winws.exe, WinDivert, *.bin), lists\, strategies.json;
/// для стратегий zapret 2 — v2\bin\ (winws2.exe, свой WinDivert, *.bin), v2\lists\, v2\lua\.
/// </summary>
public sealed class ZapretManager : IZapretRunner
{
    // Оба движка держат WinDivert и перехватывают одни и те же соединения: одновременно — только один
    private static readonly string[] EngineNames = ["winws", "winws2"];

    // Если winws не принял аргументы или не смог загрузить драйвер, он завершается почти сразу.
    private static readonly TimeSpan StartupGrace = TimeSpan.FromSeconds(1.5);

    private readonly string _zapretDir;
    private readonly string _strategiesPath;
    private readonly OutputTail _output = new();
    private IReadOnlyList<Strategy>? _strategies;
    private Process? _process;

    public ZapretManager() : this(AppPaths.ZapretDir)
    {
    }

    public ZapretManager(string zapretDir)
    {
        _zapretDir = zapretDir;
        _strategiesPath = Path.Combine(zapretDir, "strategies.json");
    }

    public IReadOnlyList<Strategy> Strategies => _strategies ??= StrategyFile.Load(_strategiesPath).Strategies;

    public bool IsRunning => _process is { HasExited: false };

    public string? LastError { get; private set; }

    public bool DriverBroken { get; private set; }

    public bool RebootHelps { get; private set; }

    // Без этих файлов движок не запустится ни с одним альтом. Пропадают они почти всегда из-за антивируса
    private static readonly string[] RequiredFiles = ["WinDivert.dll", "WinDivert64.sys", "cygwin1.dll"];

    /// <summary>Последние строки вывода winws — для отчёта.</summary>
    public IReadOnlyList<string> RecentOutput => _output.Lines;

    public async Task<bool> StartAsync(Strategy strategy, CancellationToken ct)
    {
        Stop();
        KillStrayWinws();
        LastError = null;
        DriverBroken = false;
        RebootHelps = false;

        var engine = Layout(strategy);
        var winws = engine.Exe;
        var name = Path.GetFileNameWithoutExtension(winws);
        if (!File.Exists(winws))
        {
            // Чаще всего его удалил или заблокировал антивирус
            LastError = $"Не найден {winws}. Возможно, его удалил антивирус.";
            return false;
        }
        if (RequiredFiles.FirstOrDefault(f => !File.Exists(Path.Combine(engine.Bin, f))) is { } lost)
        {
            // Альты этого движка все упадут одинаково — для перебора это как сломанный драйвер
            DriverBroken = true;
            LastError = $"Нет файла {lost} в папке {engine.Bin} — скорее всего, его удалил антивирус. " +
                        "Добавь папку FiolKid в исключения антивируса и скачай программу заново. Перезагрузка не поможет.";
            return false;
        }

        EnsureUserLists(engine.Lists);
        ApplySteam(engine.Lists, SteamViaZapret);
        _output.Clear();

        var process = new Process
        {
            // Рабочая папка — bin: оттуда стратегии на Lua (blobs.lua) берут файлы-приманки
            StartInfo = new ProcessStartInfo(winws, strategy.BuildArguments(engine.Bin, engine.Lists, engine.Lua))
            {
                WorkingDirectory = engine.Bin,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            },
        };

        try
        {
            // Программу выключили, пока готовились, — не запускать winws, который уже некому остановить
            ct.ThrowIfCancellationRequested();
            process.Start();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            LastError = $"Не удалось запустить {name}: {e.Message}";
            process.Dispose();
            return false;
        }

        _output.Attach(process);
        _process = process;

        // Ждём, пока winws скажет «capture is started» (обычно доли секунды), но не дольше StartupGrace:
        // за это время он либо готов, либо уже упал. Раньше ждали всегда полностью — подбор альтов тянулся
        var deadline = DateTime.UtcNow + StartupGrace;
        while (DateTime.UtcNow < deadline && !process.HasExited
               && !_output.Lines.Any(l => l.Contains("capture is started", StringComparison.OrdinalIgnoreCase)))
            await Task.Delay(50, ct);
        if (process.HasExited)
        {
            // Дочитать вывод до конца: строка с ошибкой могла ещё не дойти
            try
            {
                process.WaitForExit();
            }
            catch (InvalidOperationException)
            {
            }
            var lines = _output.Lines;
            var tail = string.Join(" | ", lines.TakeLast(3));
            var exitCode = process.ExitCode;
            _process = null;
            process.Dispose();

            // Ошибки драйвера winws пишет как «windivert: error …»
            if (lines.Any(l => l.Contains("windivert:", StringComparison.OrdinalIgnoreCase)))
            {
                DriverBroken = true;
                var others = OtherBypassTools();
                var (advice, reboot) = ExplainDriverError(lines);
                RebootHelps = reboot;
                LastError = $"Не открывается драйвер zapret (WinDivert). {advice} " +
                            (others.Count > 0
                                ? $"Ещё на компьютере есть другой обход блокировок ({string.Join(", ", others)}) — его нужно выключить или удалить. "
                                : "") +
                            $"Подробности: {tail}";
                return false;
            }

            LastError = $"{name} завершился с кодом {exitCode} на стратегии «{strategy.Id}»: {tail}";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Что делать человеку по коду ошибки WinDivert и поможет ли перезагрузка. Коды — ошибки Windows,
    /// которые winws печатает в строке «windivert: …».
    /// </summary>
    internal static (string Advice, bool RebootHelps) ExplainDriverError(IReadOnlyList<string> lines)
    {
        var codes = lines
            .Where(l => l.Contains("windivert", StringComparison.OrdinalIgnoreCase))
            .SelectMany(l => System.Text.RegularExpressions.Regex.Matches(l, @"\b\d{1,5}\b").Select(m => int.Parse(m.Value)))
            .ToHashSet();
        if (codes.Contains(2) || codes.Contains(3))
            return ("Нет файла драйвера WinDivert64.sys — скорее всего, его удалил антивирус. Добавь папку FiolKid в исключения " +
                    "антивируса и скачай программу заново. Перезагрузка не поможет.", false);
        if (codes.Contains(577))
            return ("Windows не принимает подпись драйвера: его блокирует антивирус или включён режим, запрещающий такие " +
                    "драйверы. Добавь папку FiolKid в исключения антивируса. Перезагрузка не поможет.", false);
        if (codes.Contains(1275))
            return ("Windows заблокировала драйвер: обычно это «Безопасность Windows → Безопасность устройства → Изоляция ядра → " +
                    "Целостность памяти» или антивирус. Перезагрузка без этого не поможет.", false);
        if (codes.Contains(1753) || codes.Contains(1058))
            return ("Выключена служба Windows «Служба базовой фильтрации» (BFE) — без неё драйвер не работает. " +
                    "Включи её и перезагрузи компьютер.", true);
        if (codes.Contains(5))
            return ("Отказано в доступе: драйвер не даёт загрузить антивирус или остался сломанный драйвер от другой программы " +
                    "обхода. Добавь папку FiolKid в исключения антивируса и перезагрузи компьютер.", true);
        return ("Перезагрузи компьютер — обычно это помогает.", true);
    }

    public void Stop()
    {
        var process = _process;
        _process = null;
        ChildProcesses.KillTree(process);
        process?.Dispose();
    }

    /// <summary>
    /// Другие программы обхода блокировок, установленные службой Windows: они держат свой драйвер WinDivert
    /// и мешают нашему. Наш winws мы и так закрываем перед запуском, а службы перезапускают свой сами.
    /// </summary>
    internal static IReadOnlyList<string> OtherBypassTools()
    {
        string[] markers = ["zapret", "goodbyedpi", "winws", "byedpi", "spoofdpi", "windivert14"];
        try
        {
            return System.ServiceProcess.ServiceController.GetServices()
                .Where(s => markers.Any(m => s.ServiceName.Contains(m, StringComparison.OrdinalIgnoreCase)
                                             || s.DisplayName.Contains(m, StringComparison.OrdinalIgnoreCase)))
                .Select(s => $"служба «{s.DisplayName}»")
                .ToList();
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return [];
        }
    }

    /// <summary>
    /// Два winws одновременно мешают друг другу, поэтому перед запуском закрываем любые другие — и winws,
    /// и winws2, в том числе от zapret-discord-youtube, если его запускали вручную.
    /// </summary>
    private static void KillStrayWinws()
    {
        foreach (var engine in EngineNames)
        {
            foreach (var process in Process.GetProcessesByName(engine))
            {
                using (process)
                    ChildProcesses.KillTree(process);
            }
        }
    }

    /// <summary>Где лежат exe, приманки, списки и Lua-скрипты для движка стратегии.</summary>
    internal (string Exe, string Bin, string Lists, string? Lua) Layout(Strategy strategy)
    {
        if (!strategy.IsWinws2)
        {
            var bin = Path.Combine(_zapretDir, "bin");
            return (Path.Combine(bin, "winws.exe"), bin, Path.Combine(_zapretDir, "lists"), null);
        }
        var root = Path.Combine(_zapretDir, "v2");
        var bin2 = Path.Combine(root, "bin");
        return (Path.Combine(bin2, "winws2.exe"), bin2, Path.Combine(root, "lists"), Path.Combine(root, "lua"));
    }

    /// <summary>Steam не открывается напрямую — убрать его из исключений и добавить в свой список zapret.</summary>
    public bool SteamViaZapret { get; set; }

    // Steam в исключениях Flowseal и наших (steamserver.net — вход в клиент)
    internal static readonly string[] SteamExcluded = ["steampowered.com", "steamcommunity.com", "steamusercontent.com", "steamserver.net"];
    internal static readonly string[] SteamDomains = [.. SteamExcluded, "steamstatic.com", "steamcontent.com", "steam-chat.com"];

    /// <summary>
    /// Пускает Steam через zapret или возвращает как было. Меняет list-exclude.txt и list-general-user.txt в папке
    /// списков движка; лишний раз файлы не переписывает.
    /// </summary>
    internal static void ApplySteam(string listsDir, bool viaZapret)
    {
        try
        {
            Rewrite(Path.Combine(listsDir, "list-exclude.txt"), lines => viaZapret
                ? lines.Where(l => !SteamExcluded.Contains(l.Trim(), StringComparer.OrdinalIgnoreCase)).ToList()
                : [.. lines, .. SteamExcluded.Where(d => !lines.Contains(d, StringComparer.OrdinalIgnoreCase))]);
            Rewrite(Path.Combine(listsDir, "list-general-user.txt"), lines => viaZapret
                ? [.. lines, .. SteamDomains.Where(d => !lines.Contains(d, StringComparer.OrdinalIgnoreCase))]
                : lines.Where(l => !SteamDomains.Contains(l.Trim(), StringComparer.OrdinalIgnoreCase)).ToList());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Списки не переписались — альт всё равно запустится, просто Steam останется как был
        }

        static void Rewrite(string path, Func<List<string>, List<string>> change)
        {
            if (!File.Exists(path))
                return;
            var lines = File.ReadAllLines(path).Where(l => l.Trim().Length > 0).ToList();
            var changed = change(lines);
            if (!changed.SequenceEqual(lines))
                File.WriteAllLines(path, changed);
        }
    }

    /// <summary>Стратегии Flowseal ссылаются на пользовательские списки; без файлов winws не стартует.</summary>
    private static void EnsureUserLists(string listsDir)
    {
        // Те же заглушки, что создаёт service.bat Flowseal
        WriteIfMissing("list-general-user.txt", "domain.example.abc");
        WriteIfMissing("list-exclude-user.txt", "domain.example.abc");
        WriteIfMissing("ipset-exclude-user.txt", "203.0.113.113/32");

        void WriteIfMissing(string name, string content)
        {
            var path = Path.Combine(listsDir, name);
            if (!File.Exists(path))
                File.WriteAllText(path, content + Environment.NewLine);
        }
    }
}
