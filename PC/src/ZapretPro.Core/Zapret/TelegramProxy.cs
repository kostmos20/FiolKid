using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZapretPro.Core.Infrastructure;

namespace ZapretPro.Core.Zapret;

public interface ITelegramProxy
{
    bool IsRunning { get; }
    string? LastError { get; }
    Task<bool> StartAsync(CancellationToken ct);
    void Stop();
}

/// <summary>
/// Локальный MTProto-прокси для Telegram: официальный TgWsProxy_windows.exe от Flowseal
/// (https://github.com/Flowseal/tg-ws-proxy) в портативном режиме.
/// Конфиг и отметки «первый запуск уже был» кладём заранее, чтобы не всплывали его окна
/// и он не проверял обновления.
/// </summary>
public sealed class TelegramProxy : ITelegramProxy
{
    public const string Host = "127.0.0.1";
    public const int Port = 1443;

    private const string ExeName = "TgWsProxy_windows.exe";

    // Распаковка PyInstaller-exe (21 МБ) при старте занимает несколько секунд, а на слабом компьютере с
    // антивирусом, который проверяет каждый распакованный файл, — и минуту. Раньше ждали 20 с и убивали
    // прокси, который вот-вот запустился бы, — и так по кругу
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(60);

    // Своя временная папка для распаковки: PyInstaller оставляет после каждой остановки _MEI* по 20 МБ,
    // за месяцы — гигабайты. Свои мы чистим, чужие (других программ) в общей TEMP не трогаем
    private static readonly string TempDir = Path.Combine(Path.GetTempPath(), "FiolKid-tg");

    private readonly string _dir;
    private readonly string _secret;
    private Process? _process;

    public TelegramProxy(string secret) : this(AppPaths.TelegramProxyDir, secret)
    {
    }

    public TelegramProxy(string dir, string secret)
    {
        if (secret.Length != 32 || !secret.All(Uri.IsHexDigit))
            throw new ArgumentException("Секрет должен быть 32 hex-символа.", nameof(secret));
        _dir = dir;
        _secret = secret.ToLowerInvariant();
    }

    public static string NewSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    /// <summary>Ссылка, по которой Telegram Desktop добавляет прокси. Префикс dd — как у самого tg-ws-proxy.</summary>
    public string ProxyLink => $"tg://proxy?server={Host}&port={Port}&secret=dd{_secret}";

    // Процесс жив, но порт так и не открыл за столько — завис: считаем не работающим, сторож перезапустит
    private static readonly TimeSpan HangLimit = TimeSpan.FromMinutes(3);
    private DateTime _startedAt;
    private bool _portSeen;

    public bool IsRunning
    {
        get
        {
            if (_process is not { HasExited: false })
                return false;
            if (_portSeen || DateTime.UtcNow - _startedAt < HangLimit)
                return true;
            return _portSeen = IsListening();
        }
    }

    private static bool IsListening()
    {
        try
        {
            return System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == Port);
        }
        catch (System.Net.NetworkInformation.NetworkInformationException)
        {
            return true;
        }
    }

    public string? LastError { get; private set; }

    public async Task<bool> StartAsync(CancellationToken ct)
    {
        Stop();
        LastError = null;

        var exe = Path.Combine(_dir, ExeName);
        if (!File.Exists(exe))
        {
            LastError = $"Не найден {exe}. Возможно, его удалил антивирус.";
            return false;
        }

        KillOurStrayCopies(exe);
        CleanTemp();
        if (await IsPortOpenAsync(ct))
        {
            LastError = $"Порт {Port} уже занят другой программой — скорее всего, отдельно запущенным TgWsProxy. Закрой её.";
            return false;
        }

        WriteConfig();

        var process = new Process
        {
            StartInfo = new ProcessStartInfo(exe)
            {
                WorkingDirectory = _dir,
                UseShellExecute = false,
                CreateNoWindow = true,
            },
        };
        try
        {
            Directory.CreateDirectory(TempDir);
            process.StartInfo.Environment["TEMP"] = TempDir;
            process.StartInfo.Environment["TMP"] = TempDir;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Не вышло — пусть распаковывается в обычную TEMP
        }
        try
        {
            process.Start();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            LastError = $"Не удалось запустить прокси Telegram: {e.Message}";
            process.Dispose();
            return false;
        }
        _process = process;
        _startedAt = DateTime.UtcNow;
        _portSeen = false;

        var deadline = DateTime.UtcNow + StartupTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (process.HasExited)
            {
                LastError = $"Прокси Telegram завершился сразу после запуска (код {process.ExitCode}).";
                _process = null;
                process.Dispose();
                return false;
            }
            if (await IsPortOpenAsync(ct))
                return _portSeen = true;
            await Task.Delay(500, ct);
        }

        // Процесс жив — значит, ещё распаковывается (антивирус проверяет файлы). Не убиваем: перезапуск начал
        // бы всё сначала. Следующая проверка увидит порт, когда он откроется
        LastError = $"Прокси Telegram не открыл порт {Port} за {StartupTimeout.TotalSeconds:0} с — похоже, его медленно " +
                    "проверяет антивирус. Жду дальше; если так будет постоянно, добавь папку FiolKid в исключения антивируса.";
        return false;
    }

    /// <summary>Остатки распаковки от прошлых запусков (прокси уже остановлен — папки никто не держит).</summary>
    private static void CleanTemp()
    {
        try
        {
            if (!Directory.Exists(TempDir))
                return;
            foreach (var dir in Directory.EnumerateDirectories(TempDir, "_MEI*"))
            {
                try
                {
                    Directory.Delete(dir, recursive: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Держит другой работающий экземпляр — в следующий раз
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void Stop()
    {
        var process = _process;
        _process = null;
        ChildProcesses.KillTree(process);
        process?.Dispose();
    }

    /// <summary>
    /// Отдаёт ссылку Telegram Desktop: он спросит «Подключить?», дальше ходит через прокси сам.
    /// Через explorer.exe — чтобы Telegram, если он не запущен, не стартовал с правами администратора.
    /// </summary>
    public void OpenInTelegram() =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{ProxyLink}\"") { UseShellExecute = false })?.Dispose();

    public static async Task<bool> IsPortOpenAsync(CancellationToken ct, int port = Port)
    {
        using var client = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await client.ConnectAsync(Host, port, timeout.Token);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    /// <summary>Портативный режим tg-ws-proxy включается папкой TgWsProxy_data рядом с exe.</summary>
    internal void WriteConfig()
    {
        var data = Path.Combine(_dir, "TgWsProxy_data");
        Directory.CreateDirectory(data);

        var config = new JsonObject
        {
            ["host"] = Host,
            ["port"] = Port,
            ["secret"] = _secret,
            ["dc_ip"] = new JsonArray("2:149.154.167.220", "4:149.154.167.220"),
            ["verbose"] = false,
            ["buf_kb"] = 256,
            ["pool_size"] = 4,
            ["log_max_mb"] = 1,
            ["check_updates"] = false,
            ["cfproxy"] = true,
            ["h2"] = true,
            ["cfproxy_user_domain_enabled"] = false,
            ["cfproxy_user_domain"] = new JsonArray(),
            ["cfproxy_worker_enabled"] = false,
            ["cfproxy_worker_domain"] = new JsonArray(),
            ["force_test_dc"] = false,
            ["no_secure"] = false,
            ["appearance"] = "auto",
            ["language"] = "ru",
            ["autostart"] = false,
        };
        File.WriteAllText(Path.Combine(data, "config.json"), config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        // Без этих отметок tg-ws-proxy при старте показывает окно-инструкцию и предупреждение про IPv6
        File.WriteAllText(Path.Combine(data, ".first_run_done_mtproto"), "");
        File.WriteAllText(Path.Combine(data, ".ipv6_warned"), "");
    }

    /// <summary>Копии из нашей папки, оставшиеся от прошлого запуска. Чужие экземпляры не трогаем.</summary>
    private static void KillOurStrayCopies(string exe)
    {
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
        {
            using (process)
            {
                if (string.Equals(ChildProcesses.PathOf(process), exe, StringComparison.OrdinalIgnoreCase))
                    ChildProcesses.KillTree(process);
            }
        }
    }
}
