using System.IO;
using System.Windows;
using ZapretPro.Core.Infrastructure;

namespace ZapretPro.App;

public partial class App : Application
{
    private Mutex? _singleInstance;
    private MainWindow? _main;

    public AppEngine Engine { get; private set; } = null!;
    public TrayIcon Tray { get; private set; } = null!;

    /// <summary>Выход по-настоящему (из меню трея), а не сворачивание окна.</summary>
    public bool IsExiting { get; private set; }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        WatchCrashes();

        if (e.Args.FirstOrDefault() == "--dns-guard")
        {
            await DnsRecoveryGuard.RunAsync(e.Args);
            Shutdown();
            return;
        }

        // Новая версия, запущенная из папки обновления: заменить файлы и запустить программу заново
        if (e.Args.FirstOrDefault() == "--apply-update" && e.Args.Length >= 3)
        {
            await Task.Run(() => ApplyUpdate(e.Args[1], int.Parse(e.Args[2])));
            Shutdown();
            return;
        }

        // Второй экземпляр запустил бы второй winws и второй VPN поверх первых. Вместо этого он просит первый
        // показать окно: после автозапуска в трей значок на Windows 11 спрятан под «^», его не найти
        _singleInstance = new Mutex(true, DnsRecoveryGuard.InstanceMutex, out var first);
        if (!first)
        {
            if (!AskFirstToShow())
                MessageBox.Show("FiolKid уже запущен — его значок (кружочек) возле часов.", "FiolKid");
            Shutdown();
            return;
        }

        // Сразу, до сторожа и возврата DNS (это до 30 секунд): второй запуск в это время тоже откроет окно
        ListenForShowRequests();
        try
        {
            Start(e);
        }
        catch (Exception ex)
        {
            // Без этого процесс жил бы без окна и значка и держал мьютекс: каждый следующий запуск говорил бы
            // «уже запущен», а значка нет
            CrashLog.Write("запуск", ex);
            MessageBox.Show($"FiolKid не запустился: {ex.Message}\n\nПодробности записаны в журнал ошибок. " +
                            "Попробуй скачать программу заново и добавить её папку в исключения антивируса.", "FiolKid");
            try
            {
                Tray?.Dispose();
            }
            catch
            {
                // Закрываемся в любом случае
            }
            _singleInstance.Dispose();
            Shutdown();
        }
    }

    private static string ShowEventName => DnsRecoveryGuard.InstanceMutex + "-Show";
    private EventWaitHandle? _showRequests;
    private bool _showWhenReady;

    /// <summary>Второй запуск: попросить уже запущенную программу показать окно. False — не вышло.</summary>
    private static bool AskFirstToShow()
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(ShowEventName, out var show))
                return false;
            using (show)
                return show.Set();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            return false;
        }
    }

    /// <summary>Ждём просьб второго запуска показать окно.</summary>
    private void ListenForShowRequests()
    {
        _showRequests = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        var thread = new Thread(() =>
        {
            while (_showRequests.WaitOne())
                Dispatcher.BeginInvoke(() =>
                {
                    // Окна ещё нет (программа запускается) — покажем, как только появится
                    if (_main is null)
                        _showWhenReady = true;
                    else
                        ShowMain();
                });
        }) { IsBackground = true, Name = "FiolKid show requests" };
        thread.Start();
    }

    /// <summary>Запуск из архива или временной папки: Windows может удалить файлы прямо во время работы.</summary>
    private static string? TempFolderWarning()
    {
        var dir = AppContext.BaseDirectory;
        var temp = Path.GetTempPath();
        if (!dir.StartsWith(temp, StringComparison.OrdinalIgnoreCase) && !dir.Contains(@"\Temp1_", StringComparison.OrdinalIgnoreCase)
            && !dir.Contains(@"\Rar$", StringComparison.OrdinalIgnoreCase)
            && !dir.Contains(@"\Temp\", StringComparison.OrdinalIgnoreCase))
            return null;
        return "FiolKid запущен прямо из архива или временной папки. Так антивирус и Windows могут удалить его файлы " +
               "посреди работы — и всё сломается. Распакуй архив целиком в обычную папку (например, «Документы\\FiolKid») " +
               "и запускай оттуда.";
    }

    private void Start(StartupEventArgs e)
    {
        if (TempFolderWarning() is { } warning)
            MessageBox.Show(warning, "FiolKid");

        // Сторож — до Job Object: иначе он завершился бы вместе с программой и не успел вернуть DNS
        string? guardError = null;
        try
        {
            DnsRecoveryGuard.Start();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            guardError = ex.Message;
        }

        // До запуска winws и прокси: тогда они завершатся вместе с программой, даже если она упадёт
        ChildProcesses.BindToCurrentProcess();

        // Задача автозапуска до 1.4.3 запускала программу с приоритетом «ниже обычного», и его наследовали winws,
        // sing-box и прокси Telegram — в играх лагали голос Discord и YouTube. Поднимаем и переписываем задачу
        using (var self = System.Diagnostics.Process.GetCurrentProcess())
        {
            if (self.PriorityClass is System.Diagnostics.ProcessPriorityClass.BelowNormal or System.Diagnostics.ProcessPriorityClass.Idle)
                self.PriorityClass = System.Diagnostics.ProcessPriorityClass.Normal;
        }
        if (e.Args.Contains("--tray"))
            _ = Task.Run(() =>
            {
                try
                {
                    if (Autostart.IsEnabled())
                        Autostart.Enable(Environment.ProcessPath!);
                }
                catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
                {
                }
            });

        Engine = new AppEngine();
        if (guardError is not null)
            Engine.Note($"Сторож DNS не запустился ({guardError}): если программа упадёт, DNS вернётся только при следующем запуске");
        _main = new MainWindow(Engine);
        Tray = new TrayIcon(Engine, ShowMain, ExitAsync);

        // --tray: запуск при входе в Windows (этап 6) — сразу в трей, без окна
        if (!e.Args.Contains("--tray") || _showWhenReady)
            _main.Show();

        if (Engine.WasEnabled)
            Engine.TurnOn();
        Engine.StartUpdateChecks();
    }

    /// <summary>
    /// Ошибка в окне — записать и жить дальше (без этого программа молча закрывалась). Ошибка в фоновом
    /// потоке процесс всё равно завершит, но причина останется в файле и попадёт в отчёт.
    /// </summary>
    private void WatchCrashes()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            CrashLog.Write("окно", args.Exception);
            args.Handled = true;
            try
            {
                Engine?.Note($"Ошибка в программе (работаю дальше): {args.Exception.GetType().Name}: {args.Exception.Message}");
            }
            catch
            {
                // Записать в журнал не вышло — главное, что не упали
            }
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                CrashLog.Write("фон", ex);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            CrashLog.Write("задача", args.Exception);
            args.SetObserved();
        };
    }

    public void ShowMain()
    {
        if (_main is null)
            return;
        _main.Show();
        if (_main.WindowState == WindowState.Minimized)
            _main.WindowState = WindowState.Normal;
        _main.Activate();
    }

    public async Task ExitAsync()
    {
        if (IsExiting)
            return;
        IsExiting = true;
        _main?.Hide();
        // remember: false — при следующем запуске программа включится, если была включена
        await Engine.TurnOffAsync(remember: false);
        Tray.Dispose();
        Shutdown();
    }

    /// <summary>
    /// Установить скачанное обновление: выключить zapret, VPN и прокси (и вернуть DNS), запустить новую
    /// версию из папки обновления — она дождётся нашего выхода и заменит файлы — и закрыться.
    /// Программа включена — после обновления включится сама (настройка «была включена» сохраняется).
    /// </summary>
    public async Task InstallUpdateAsync(string newAppDir)
    {
        if (IsExiting)
            return;
        IsExiting = true;
        _main?.Hide();
        await Engine.TurnOffAsync(remember: false);
        try
        {
            var installDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            ChildProcesses.StartDetached(Path.Combine(newAppDir, "FiolKid.exe"),
                $"--apply-update \"{installDir}\" {Environment.ProcessId}");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            // Не запустилось — остаёмся на старой версии и включаемся обратно
            Engine.Note($"Не удалось запустить установку обновления: {ex.Message}");
            IsExiting = false;
            ShowMain();
            if (Engine.WasEnabled)
                Engine.TurnOn();
            return;
        }
        Tray.Dispose();
        Shutdown();
    }

    /// <summary>Работает в новой версии: заменить файлы старой и запустить её. Журнал — update\update.log.</summary>
    private static void ApplyUpdate(string installDir, int oldPid)
    {
        var workDir = Path.Combine(AppPaths.DataDir, "update");
        Directory.CreateDirectory(workDir);
        var log = Path.Combine(workDir, "update.log");
        void Log(string line) => File.AppendAllText(log, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {line}{Environment.NewLine}");

        var installExe = Path.Combine(installDir, "FiolKid.exe");
        try
        {
            Log($"Устанавливаю {Core.Update.Updater.Current} в {installDir}");
            Core.Update.UpdateApplier.WaitForExit(oldPid, installExe, TimeSpan.FromSeconds(60));
            Core.Update.UpdateApplier.Apply(AppContext.BaseDirectory, installDir, Path.Combine(workDir, Core.Update.UpdateApplier.BackupFolder), Log);
            Log("Готово");
        }
        catch (Exception ex)
        {
            Log($"ОШИБКА: {ex}");
            MessageBox.Show($"Обновление не установилось: {ex.Message}\n\nПрограмма осталась прежней версии.", "FiolKid");
        }
        // Запускаем программу из её обычной папки — новую версию или, если не вышло, прежнюю
        try
        {
            ChildProcesses.StartDetached(installExe, "");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            // Чаще всего новый FiolKid.exe унёс антивирус — без сообщения программа просто исчезла бы
            Log($"Не запустилась программа: {ex}");
            MessageBox.Show($"Не удалось запустить FiolKid после обновления: {ex.Message}\n\n" +
                            $"Скорее всего, его удалил антивирус. Файл: {installExe}. Добавь папку программы в исключения " +
                            "антивируса и скачай FiolKid заново.", "FiolKid");
        }
    }

    /// <summary>Выключение или перезагрузка Windows: успеть снять VPN и драйвер.</summary>
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        if (Engine is null)
            return;
        IsExiting = true;
        Task.Run(() => Engine.TurnOffAsync(remember: false)).Wait(TimeSpan.FromSeconds(15));
    }
}
