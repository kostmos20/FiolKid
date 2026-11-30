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

    /// <summary>Последние строки вывода winws — для отчёта.</summary>
    public IReadOnlyList<string> RecentOutput => _output.Lines;

    public async Task<bool> StartAsync(Strategy strategy, CancellationToken ct)
    {
        Stop();
        KillStrayWinws();
        LastError = null;
        DriverBroken = false;

        var engine = Layout(strategy);
        var winws = engine.Exe;
        var name = Path.GetFileNameWithoutExtension(winws);
        if (!File.Exists(winws))
        {
            // Чаще всего его удалил или заблокировал антивирус
            LastError = $"Не найден {winws}. Возможно, его удалил антивирус.";
            return false;
        }

        EnsureUserLists(engine.Lists);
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
                LastError = "Не открывается драйвер zapret (WinDivert). Перезагрузи компьютер — обычно это помогает. " +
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
