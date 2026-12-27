using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using ZapretPro.Core.Health;
using ZapretPro.Core.Infrastructure;
using ZapretPro.Core.Key;
using ZapretPro.Core.Vpn;

namespace ZapretPro.App;

/// <summary>
/// Главное окно — зимний пульт: меню слева с кнопкой «Включить всё», справа четыре плитки с тумблерами,
/// игры через VPN и что происходило. Без технических слов.
/// </summary>
public partial class MainWindow : Window
{
    private const double DesignWidth = 1160;
    private const double DesignHeight = 800;

    private readonly AppEngine _engine;
    private readonly Storyboard _blink;
    private bool _busy;
    private bool _blinking;
    private bool? _painted;
    private string _section = "home";
    private FrameworkElement? _page;
    private string? _gamesShown;
    private string? _recentShown;

    private enum PickKind { Zapret, Vpn }
    private PickKind _pickKind;

    public MainWindow(AppEngine engine)
    {
        InitializeComponent();
        _engine = engine;
        _blink = BuildBlink();
        VersionText.Text = $"v{typeof(MainWindow).Assembly.GetName().Version?.ToString(3)}";
        FitToScreen();

        _engine.StatusChanged += () => Dispatcher.BeginInvoke(Refresh);
        _engine.LogAdded += _ => Dispatcher.BeginInvoke(RefreshRecent);

        YouTubeCard.Toggled += on => _ = TogglePartAsync(Service.YouTube, on);
        DiscordCard.Toggled += on => _ = TogglePartAsync(Service.Discord, on);
        TelegramCard.Toggled += on => _ = TogglePartAsync(Service.Telegram, on);
        AiCard.Toggled += on => _ = TogglePartAsync(Service.Ai, on);
        YouTubeCard.ChipClick += (_, _) => OpenPicks(YouTubeCard, PickKind.Zapret);
        DiscordCard.ChipClick += (_, _) => OpenPicks(DiscordCard, PickKind.Zapret);
        TelegramCard.ChipClick += async (_, _) => await TelegramActionAsync();
        AiCard.ChipClick += (_, _) => VpnChip();

        GamesTab.Init(engine);
        GamesTab.Toast += ShowToast;
        LogTab.Init(engine);
        SettingsTab.Init(engine);
        LogTab.Toast += ShowToast;
        SettingsTab.Toast += ShowToast;

        _countdown.Tick += (_, _) => CountdownText.Text = NewYear.Countdown(DateTime.Now);

        Loaded += (_, _) =>
        {
            Select("home");
            Refresh();
            AnimateCardsIn();
            NewYear.BuildSnow(Snow, _newYear, Math.Max(ActualWidth, DesignWidth), Math.Max(ActualHeight, DesignHeight), 70);
            NewYear.BuildGarland(Garland, _newYear, Math.Max(ActualWidth, DesignWidth) - 32, 24);
            ApplyNewYear(_engine.Settings.NewYearTheme != false);
        };
        // Окно спрятано в трей или свёрнуто — анимации стоят и не тратят процессор
        IsVisibleChanged += (_, _) => UpdateAnimationsRunning();
        StateChanged += (_, _) =>
        {
            // Развёрнутое окно без рамки Windows вылезает за край экрана на толщину рамки
            Root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
            UpdateAnimationsRunning();
        };
    }

    /// <summary>
    /// Окно по макету 1160×800, но не больше рабочей области экрана (на 1366×768 и 1280×720 — сколько влезет,
    /// остальное прокручивается). По центру.
    /// </summary>
    private void FitToScreen()
    {
        var area = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, area.Width);
        MinHeight = Math.Min(MinHeight, area.Height);
        Width = Math.Min(DesignWidth, area.Width);
        Height = Math.Min(DesignHeight, area.Height);
        Left = area.Left + (area.Width - Width) / 2;
        Top = area.Top + (area.Height - Height) / 2;
    }

    private bool Showing => IsVisible && WindowState != WindowState.Minimized;

    private readonly Storyboard _newYear = new();
    private readonly System.Windows.Threading.DispatcherTimer _countdown = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _newYearOn;

    /// <summary>Включить или выключить новогоднее оформление (переключатель в настройках).</summary>
    public void ApplyNewYear(bool on)
    {
        _newYearOn = on;
        // Снежные шапки на плитках нарисованы в самих картинках, поэтому здесь только падающий снег,
        // гирлянда, таймер и шапка над меню
        Garland.Visibility = NewYearPanel.Visibility = MenuSnow.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        UpdateSnow();
        if (on)
        {
            CountdownText.Text = NewYear.Countdown(DateTime.Now);
            _newYear.Begin(this, true);
        }
        else
            _newYear.Stop(this);
        UpdateAnimationsRunning();
    }

    private void UpdateSnow() =>
        Snow.Visibility = _newYearOn && _section == "home" ? Visibility.Visible : Visibility.Collapsed;

    private void UpdateAnimationsRunning()
    {
        if (Showing)
        {
            if (_blinking)
                _blink.Resume(this);
            if (_newYearOn)
            {
                _newYear.Resume(this);
                _countdown.Start();
            }
        }
        else
        {
            _blink.Pause(this);
            _newYear.Pause(this);
            _countdown.Stop();
        }
    }

    // ---------- Меню ----------

    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string section })
            Select(section);
    }

    /// <summary>Показать раздел меню. «YouTube и Discord», «Telegram», «VPN» и «Настройки» — части страницы настроек.</summary>
    private void Select(string section)
    {
        _section = section;
        FrameworkElement page = section switch
        {
            "games" => GamesTab,
            "log" => LogTab,
            "zapret" or "telegram" or "vpn" or "settings" => SettingsTab,
            _ => HomePage,
        };
        foreach (var p in new FrameworkElement[] { HomePage, GamesTab, LogTab, SettingsTab })
            p.Visibility = p == page ? Visibility.Visible : Visibility.Collapsed;

        var items = new (Button Button, string Section)[]
        {
            (NavHome, "home"), (NavZapret, "zapret"), (NavTelegram, "telegram"), (NavVpn, "vpn"),
            (NavGames, "games"), (NavLog, "log"), (NavSettings, "settings"),
        };
        foreach (var (button, own) in items)
        {
            var selected = own == section;
            button.Background = selected ? new SolidColorBrush(Color.FromArgb(0x2E, 0xE6, 0xC7, 0x93)) : Brushes.Transparent;
            button.Foreground = (Brush)FindResource(selected ? "WinterWarm" : "WinterNav");
        }

        // Не на главной улица уходит в тень и размывается, гирлянда тускнеет, а снег не идёт — читаемость важнее
        var home = page == HomePage;
        var fade = TimeSpan.FromMilliseconds(300);
        Scene.BeginAnimation(OpacityProperty, new DoubleAnimation(home ? 1 : 0.42, fade));
        SceneBlur.BeginAnimation(System.Windows.Media.Effects.BlurEffect.RadiusProperty, new DoubleAnimation(home ? 0 : 3, fade));
        SubShade.BeginAnimation(OpacityProperty, new DoubleAnimation(home ? 0 : 1, fade));
        Garland.BeginAnimation(OpacityProperty, new DoubleAnimation(home ? 1 : 0.4, fade));
        UpdateSnow();

        if (page == GamesTab)
            GamesTab.Refresh();
        if (page == LogTab)
            LogTab.Refresh();
        if (page == SettingsTab)
            SettingsTab.ShowSection(section switch
            {
                "zapret" => SettingsPage.Section.Zapret,
                "telegram" => SettingsPage.Section.Telegram,
                "vpn" => SettingsPage.Section.Vpn,
                _ => SettingsPage.Section.All,
            });

        // Плавное появление: и при смене страницы, и при смене раздела настроек
        _page = page;
        var shift = new TranslateTransform(0, 14);
        page.RenderTransform = shift;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        page.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
        shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
    }

    // ---------- Состояние ----------

    /// <summary>Перерисовать всё по текущему состоянию.</summary>
    public void Refresh()
    {
        var on = _engine.IsOn;
        var status = _engine.Status;
        var looks = Enum.GetValues<Service>().ToDictionary(s => s, _engine.Look);
        var state = status.State;
        var zapretOn = _engine.ServiceOn(Service.YouTube);
        var searching = zapretOn && state == ZapretState.Searching;

        var zapretStatus = !zapretOn ? null
            : searching && status.Measuring ? $"Замеряю альты: {status.StrategyNumber} из {status.StrategyCount}"
            : searching ? "Подбираю альт…"
            : null;
        YouTubeCard.Show(looks[Service.YouTube], zapretOn, zapretStatus);
        DiscordCard.Show(looks[Service.Discord], zapretOn, zapretStatus);
        TelegramCard.Show(looks[Service.Telegram], _engine.ServiceOn(Service.Telegram));
        AiCard.Show(looks[Service.Ai], _engine.ServiceOn(Service.Ai));
        RefreshChips(looks);

        // Проблемы считаем только у включённых сервисов
        var problems = looks.Values.Count(l => l is ServiceLook.NotWorking or ServiceLook.NeedsConnect);
        var checking = looks.Values.Any(l => l == ServiceLook.Checking);
        var connecting = on && _engine.ServiceOn(Service.Ai) && status.Vpn.State == VpnState.Connecting;
        (Headline.Text, Subline.Text) = (on, state) switch
        {
            (false, _) => ("Выключено", "Нажми «Включить всё» или включи только нужное тумблером на плитке."),
            _ when status.NeedsReboot => ("Перезагрузи компьютер", "Драйвер обхода блокировок завис — после перезагрузки всё заработает"),
            _ when searching && status.Measuring
                => ("Замеряю скорость…", $"Пробую альт {status.StrategyNumber} из {status.StrategyCount}, пару минут видео может подтормаживать"),
            _ when searching => ("Подбираю лучший альт…", "Это может занять пару минут"),
            (true, ZapretState.NoInternet) when zapretOn => ("Нет интернета", "Проверь, подключён ли компьютер к интернету"),
            _ when checking => ("Проверяю…", "Сейчас всё проверю"),
            _ when connecting => ("Подключаем…", "Обычно это занимает несколько секунд."),
            _ when problems == 0 => ("Всё работает", "Можно пользоваться привычными сервисами."),
            _ when looks[Service.Telegram] == ServiceLook.NeedsConnect && problems == 1
                => ("Почти всё работает", "Осталось подключить Telegram — нажми «Подключить Telegram» на его плитке"),
            _ when _engine.DnsSpoofText is { Problem: true } spoof
                => ("Провайдер подменяет DNS", spoof.Text + ". Сайты в браузере могут не открываться — пришли отчёт из «Журнала»"),
            _ => ("Почти всё работает", "Если не наладится само — открой «Журнал» и пришли отчёт"),
        };
        var busy = searching || checking || connecting;
        PaintPower(on);
        PowerLabel.Text = !on ? "Включить всё" : searching || connecting ? "Подключаем…" : "Выключить";
        CheckButton.IsEnabled = on && !checking;
        CheckButton.Content = checking ? "Проверяю…" : "Проверить сейчас";

        // Точки в меню: зелёная — работает, жёлтая — проверяю или нужно действие, красная — не работает
        SetDot(DotZapret, Worse(looks[Service.YouTube], looks[Service.Discord]));
        SetDot(DotTelegram, looks[Service.Telegram]);
        SetDot(DotVpn, looks[Service.Ai]);

        // Вышло обновление — вместо тихой строки внизу ссылка на него
        if (_engine.Update is { } update)
        {
            FooterQuiet.Visibility = Visibility.Hidden;
            UpdateButton.Visibility = Visibility.Visible;
            UpdateText.Text = _engine.UpdateBusy ? _engine.UpdateStatus : $"Вышла версия {update.Version} — обновить";
            UpdateButton.IsEnabled = !_engine.UpdateBusy;
        }
        else
        {
            FooterQuiet.Visibility = Visibility.Visible;
            UpdateButton.Visibility = Visibility.Collapsed;
        }
        // Игровой режим действует — говорим об этом внизу главной
        FooterText.Text = on && _engine.GameModeText is { } gameMode ? gameMode
            : _engine.DnsSpoofText is { } dnsSpoof ? dnsSpoof.Text
            : "Привычные сайты работают как обычно";
        RefreshGames();
        RefreshRecent();
        SetBlinking(busy);
    }

    private static ServiceLook Worse(ServiceLook a, ServiceLook b)
    {
        static int Rank(ServiceLook l) => l switch
        {
            ServiceLook.NotWorking => 4,
            ServiceLook.NeedsConnect or ServiceLook.NeedsKey => 3,
            ServiceLook.Checking => 2,
            ServiceLook.Working => 1,
            _ => 0,
        };
        return Rank(a) >= Rank(b) ? a : b;
    }

    private static void SetDot(System.Windows.Shapes.Ellipse dot, ServiceLook look)
    {
        Color? color = look switch
        {
            ServiceLook.Working => Color.FromRgb(0x8F, 0xCF, 0x9A),
            ServiceLook.Checking or ServiceLook.NeedsConnect => Color.FromRgb(0xE6, 0xC7, 0x7E),
            ServiceLook.NotWorking => Color.FromRgb(0xE3, 0x86, 0x78),
            _ => null,
        };
        dot.Visibility = color is null ? Visibility.Collapsed : Visibility.Visible;
        if (color is { } c)
            dot.Fill = new SolidColorBrush(c);
    }

    /// <summary>Строки внизу плиток: какой альт и сервер сейчас, Telegram — что нажать.</summary>
    private void RefreshChips(Dictionary<Service, ServiceLook> looks)
    {
        var settings = _engine.Settings;
        var status = _engine.Status;
        var manual = settings.EffectiveStrategyMode == StrategyModes.Manual;
        var alt = manual ? settings.ManualStrategyId
            : _engine.ServiceOn(Service.YouTube) && status.StrategyId is { } now ? now
            : settings.LastStrategyId;
        var open = PickPopup.IsOpen;
        var altText = alt ?? "Сам подберёт самый быстрый";
        var altSide = alt is null ? "" : AltSpeed(alt);
        YouTubeCard.SetChip(altText, altSide, expanded: open && _pickKind == PickKind.Zapret && PickPopup.PlacementTarget == YouTubeCard.ChipElement);
        DiscordCard.SetChip(altText, altSide, expanded: open && _pickKind == PickKind.Zapret && PickPopup.PlacementTarget == DiscordCard.ChipElement);

        TelegramCard.SetChip(looks[Service.Telegram] switch
        {
            ServiceLook.NeedsConnect or ServiceLook.AppClosed => "Подключить Telegram",
            ServiceLook.NotWorking => "Перезапустить прокси",
            _ => "Через прокси, без VPN",
        }, "", opensPage: true);

        if (!_engine.HasVpnCredentials)
            AiCard.SetChip("Вставить ключ или ссылку", "", opensPage: true);
        else if (_engine.Servers() is { Count: > 0 } servers)
        {
            var auto = settings.ServerAutoSelect != false;
            var chosen = _engine.ChosenServers;
            var current = auto
                ? servers.FirstOrDefault(s => chosen.Contains(s.Server.Name))
                : servers.FirstOrDefault(s => s.Server.Key == settings.ManualServerKey);
            var name = current.Server?.Name ?? (auto ? "Сам подберёт самый быстрый" : "Сервер не выбран");
            AiCard.SetChip(name, current.Score is { PingMs: { } ping } ? $"{ping:0} мс" : "",
                expanded: open && _pickKind == PickKind.Vpn);
        }
        else
            AiCard.SetChip(status.Vpn.Profile is { Length: > 0 } profile ? profile : "Ключ Amnezia", "", opensPage: true);
    }

    /// <summary>Скорость альта по последнему замеру: сколько секунд заняла загрузка проверочных страниц.</summary>
    private string AltSpeed(string id) =>
        (_engine.Settings.StrategyBenchmark ?? []).FirstOrDefault(b => b.Id == id) is { Milliseconds: >= 0 } b && b.Ok > 0
            ? $"{b.Milliseconds / 1000:0.0} с"
            : "";

    // ---------- Тумблеры плиток ----------

    private async Task TogglePartAsync(Service service, bool on)
    {
        var part = AppEngine.PartOf(service);
        if (part == WatchdogParts.Zapret && (service == Service.YouTube || service == Service.Discord))
            ShowToast(on ? "YouTube и Discord работают через один обход — включаю оба"
                : "YouTube и Discord работают через один обход — выключаю оба");
        else if (service == Service.Ai && on && !_engine.HasVpnCredentials)
            ShowToast("Для VPN нужен ключ — нажми «Вставить ключ или ссылку» на плитке");
        try
        {
            await _engine.SetPartAsync(part, on);
        }
        catch (Exception ex)
        {
            CrashLog.Write("тумблер плитки", ex);
            ShowToast($"Не получилось: {ex.Message}");
        }
        Refresh();
    }

    // ---------- Выпадающие списки альтов и серверов ----------

    private sealed record Pick(string Title, string Right, bool Selected, Action Choose);

    private List<Pick> _picks = [];

    private void OpenPicks(ServiceCard card, PickKind kind)
    {
        if (PickPopup.IsOpen && PickPopup.PlacementTarget == card.ChipElement)
        {
            PickPopup.IsOpen = false;
            return;
        }
        _pickKind = kind;
        PickPopup.PlacementTarget = card.ChipElement;
        PickPopup.MinWidth = Math.Max(320, card.ChipElement.ActualWidth);
        PickSearch.Text = "";
        FillPicks();
        PickPopup.IsOpen = true;
        Refresh();
        if (PickSearch.Visibility == Visibility.Visible)
            PickSearch.Focus();
    }

    private void FillPicks()
    {
        var settings = _engine.Settings;
        if (_pickKind == PickKind.Zapret)
        {
            var manual = settings.EffectiveStrategyMode == StrategyModes.Manual;
            var current = _engine.ServiceOn(Service.YouTube) ? _engine.Status.StrategyId : null;
            _picks = [new Pick("Сам подберёт самый быстрый", "", !manual, () =>
            {
                _engine.SetStrategyMode(StrategyModes.Fastest, null);
                ShowToast("Буду сам брать самый быстрый альт");
            })];
            _picks.AddRange(_engine.StrategyIds.Select(id => new Pick(id,
                string.Join(" · ", new[] { id == current ? "сейчас" : null, AltSpeed(id) is { Length: > 0 } s ? s : null }.OfType<string>()),
                manual && settings.ManualStrategyId == id, () =>
                {
                    _engine.SetStrategyMode(StrategyModes.Manual, id);
                    ShowToast($"Включаю альт «{id}»");
                })));
            var measuring = _engine.Status.Measuring;
            var canMeasure = _engine.ServiceOn(Service.YouTube) && !measuring;
            PickAction1.Content = measuring ? "Замеряю…" : "Замерить";
            PickAction2.Content = "Все альты";
            PickAction1.IsEnabled = PickAction2.IsEnabled = canMeasure;
            PickAction1.ToolTip = "Быстрый замер и точный — лучших; пару минут видео может подтормаживать";
            PickAction2.ToolTip = "Замерить каждый альт до одного — несколько минут";
            PickNote.Text = canMeasure || measuring ? "" : "Замерить можно, когда YouTube и Discord включены";
        }
        else
        {
            var auto = settings.ServerAutoSelect != false;
            var chosen = _engine.ChosenServers;
            _picks = [new Pick("Сам подберёт самый быстрый", "", auto, () =>
            {
                _engine.SetServerChoice(true, null);
                ShowToast("Буду сам выбирать самый быстрый сервер");
            })];
            _picks.AddRange(_engine.Servers().Select(x => new Pick(x.Server.Name,
                x.Score switch
                {
                    null => "",
                    { Works: false } => "не отвечает",
                    { PingMs: { } ping } => $"{(chosen.Contains(x.Server.Name) ? "сейчас · " : "")}{ping:0} мс",
                    _ => "",
                },
                !auto && settings.ManualServerKey == x.Server.Key, () =>
                {
                    _engine.SetServerChoice(false, x.Server.Key);
                    ShowToast($"Подключаюсь через «{x.Server.Name}»");
                })));
            var measuring = _engine.MeasuringServers;
            PickAction1.Content = measuring ? "Замеряю…" : "Замерить";
            PickAction2.Content = "Ключи и подписка";
            PickAction1.IsEnabled = !measuring;
            PickAction2.IsEnabled = true;
            PickAction1.ToolTip = "Замерить задержку и скорость каждого сервера";
            PickAction2.ToolTip = null;
            PickNote.Text = "";
        }
        // В подписке бывают сотни серверов — тогда сверху поиск
        PickSearch.Visibility = _picks.Count > 12 ? Visibility.Visible : Visibility.Collapsed;
        ShowPicks();
    }

    private const int MaxPicksShown = 150;

    private void ShowPicks()
    {
        var query = PickSearch.Text.Trim();
        var matching = _picks.Where((p, i) => i == 0 || query.Length == 0 || p.Title.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        PickList.Children.Clear();
        foreach (var pick in matching.Take(MaxPicksShown))
            PickList.Children.Add(PickRow(pick));
        var hidden = matching.Count - MaxPicksShown;
        var note = hidden > 0 ? $"И ещё {hidden} — найди нужный поиском" : "";
        if (PickNote.Text.Length > 0 && hidden <= 0 && _pickKind == PickKind.Zapret)
            note = PickNote.Text;
        PickNote.Text = note;
        PickNote.Visibility = note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private Button PickRow(Pick pick)
    {
        var ring = new System.Windows.Shapes.Ellipse
        {
            Width = 16, Height = 16, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center,
            Stroke = new SolidColorBrush(pick.Selected ? Color.FromRgb(0xE6, 0xC7, 0x93) : Color.FromRgb(0x86, 0x8C, 0x9B)),
            StrokeThickness = pick.Selected ? 5 : 2,
        };
        var right = new TextBlock
        {
            Text = pick.Right, FontSize = 13, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(Color.FromRgb(0xC9, 0xC4, 0xBC)),
        };
        DockPanel.SetDock(ring, Dock.Left);
        DockPanel.SetDock(right, Dock.Right);
        var row = new DockPanel();
        row.Children.Add(ring);
        row.Children.Add(right);
        row.Children.Add(new TextBlock
        {
            Text = pick.Title, FontSize = 14, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = pick.Selected ? FontWeights.SemiBold : FontWeights.Normal,
        });
        var button = new Button
        {
            Style = (Style)FindResource("PickButton"), Content = row, Margin = new Thickness(0, 0, 0, 2),
            Background = pick.Selected ? new SolidColorBrush(Color.FromArgb(0x24, 0xE6, 0xC7, 0x93)) : Brushes.Transparent,
        };
        button.Click += (_, _) =>
        {
            PickPopup.IsOpen = false;
            pick.Choose();
            Refresh();
        };
        return button;
    }

    private void PickSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        PickSearchHint.Visibility = PickSearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowPicks();
    }

    private void PickPopup_Closed(object? sender, EventArgs e) => Refresh();

    private async void PickAction_Click(object sender, RoutedEventArgs e)
    {
        var first = sender == PickAction1;
        if (_pickKind == PickKind.Vpn && !first)
        {
            PickPopup.IsOpen = false;
            Select("vpn");
            return;
        }
        PickAction1.IsEnabled = PickAction2.IsEnabled = false;
        PickPopup.IsOpen = false;
        if (_pickKind == PickKind.Zapret)
        {
            ShowToast(first ? "Подбираю самый быстрый альт — пару минут YouTube и Discord могут подтормаживать"
                : "Замеряю все альты до одного — это несколько минут, YouTube и Discord могут подтормаживать");
            await _engine.BenchmarkStrategiesAsync(all: !first);
        }
        else
        {
            ShowToast("Замеряю серверы…");
            await _engine.MeasureServersAsync();
            ShowToast("Замер серверов готов");
        }
        Refresh();
    }

    /// <summary>Строка на плитке VPN: нет ключа — вставить из буфера, есть подписка — список серверов, иначе — страница VPN.</summary>
    private void VpnChip()
    {
        if (!_engine.HasVpnCredentials)
            PasteKey();
        else if (_engine.Servers().Count > 0)
            OpenPicks(AiCard, PickKind.Vpn);
        else
            Select("vpn");
    }

    // ---------- Игры и журнал на главной ----------

    private const int HomeGames = 4;

    /// <summary>Игры через VPN: сначала добавленные, потом найденные, которым обычно нужен VPN.</summary>
    private void RefreshGames()
    {
        var added = _engine.Games;
        var suggested = _engine.FoundGames
            .Where(g => !added.Any(a => string.Equals(a.Path, g.Path, StringComparison.OrdinalIgnoreCase)) && _engine.UsuallyNeedsVpn(g.Name, g.Path))
            .Select(g => (g.Name, g.Path, On: false));
        var rows = added.Select(g => (g.Name, g.Path, On: true)).Concat(suggested).Take(HomeGames).ToList();
        var signature = string.Join("|", rows.Select(r => $"{r.Path}{r.On}"));
        if (signature == _gamesShown)
            return;
        _gamesShown = signature;
        GamesList.Children.Clear();
        foreach (var (name, path, on) in rows)
        {
            var toggle = new CheckBox
            {
                Style = (Style)FindResource("Switch"), IsChecked = on, MinHeight = 40,
                Content = new TextBlock { Text = name, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis },
                ToolTip = $"{name} через VPN",
            };
            toggle.Click += (_, _) =>
            {
                if (toggle.IsChecked == true)
                    ShowToast(_engine.AddGame(path, name) ?? $"{name} — через VPN");
                else
                {
                    _engine.RemoveGame(path);
                    ShowToast($"{name} — снова без VPN");
                }
                _gamesShown = null;
                Refresh();
            };
            GamesList.Children.Add(toggle);
        }
        GamesEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private const int HomeLogLines = 4;

    /// <summary>Последние строки журнала: время и что случилось.</summary>
    private void RefreshRecent()
    {
        var lines = _engine.Log.TakeLast(HomeLogLines).Reverse().ToList();
        var signature = string.Join("\n", lines);
        if (signature == _recentShown)
            return;
        _recentShown = signature;
        RecentList.Children.Clear();
        foreach (var line in lines)
        {
            var time = System.Text.RegularExpressions.Regex.Match(line, @"^(\d\d\.\d\d )?(\d\d:\d\d):\d\d");
            var message = time.Success ? line[time.Length..].TrimStart() : line;
            var row = new DockPanel { Margin = new Thickness(0, 5, 0, 5) };
            var clock = new TextBlock
            {
                Text = time.Success ? time.Groups[2].Value : "", Width = 46, FontSize = 13,
                Foreground = new SolidColorBrush(Color.FromRgb(0xA9, 0xAC, 0xB8)),
            };
            DockPanel.SetDock(clock, Dock.Left);
            row.Children.Add(clock);
            row.Children.Add(new TextBlock
            {
                Text = message, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = message,
                Foreground = new SolidColorBrush(Color.FromRgb(0xE2, 0xDE, 0xD8)),
            });
            RecentList.Children.Add(row);
        }
        RecentEmpty.Visibility = lines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AllGames_Click(object sender, RoutedEventArgs e) => Select("games");

    private async void CopyReport_Click(object sender, RoutedEventArgs e)
    {
        CopyReportButton.IsEnabled = false;
        CopyReportButton.Content = "Собираю…";
        try
        {
            var report = await _engine.BuildFullReportAsync();
            Clipboard.SetText(report);
            ShowToast("Отчёт скопирован — вставь его в сообщение (Ctrl+V)");
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            ShowToast("Не получилось скопировать — сохрани отчёт файлом в «Журнале»");
        }
        finally
        {
            CopyReportButton.Content = "Скопировать отчёт";
            CopyReportButton.IsEnabled = true;
        }
    }

    private async void Check_Click(object sender, RoutedEventArgs e)
    {
        CheckButton.IsEnabled = false;
        CheckButton.Content = "Проверяю…";
        await _engine.CheckNowAsync(manual: true);
        Refresh();
    }

    // ---------- Кнопка ----------

    /// <summary>Огонёк на кнопке мигает, пока подключаемся и проверяем.</summary>
    private void SetBlinking(bool blinking)
    {
        if (blinking == _blinking)
            return;
        _blinking = blinking;
        if (blinking)
        {
            _blink.Begin(this, true);
            if (!Showing)
                _blink.Pause(this);
        }
        else
        {
            _blink.Stop(this);
            ButtonLight.Opacity = 0;
        }
    }

    private async void Power_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;
        _busy = true;
        PowerButton.IsEnabled = false;
        Press(PowerShift);
        try
        {
            if (_engine.IsOn)
            {
                Headline.Text = "Выключаю…";
                Subline.Text = "";
                await _engine.TurnOffAsync();
            }
            else
                _engine.TurnOn(WatchdogParts.All);
        }
        finally
        {
            _busy = false;
            PowerButton.IsEnabled = true;
            Refresh();
        }
    }

    private async void Update_Click(object sender, RoutedEventArgs e) => await InstallUpdateAsync();

    /// <summary>
    /// Скачать, проверить подпись и установить обновление. На минуту всё выключится: программа закроется,
    /// новая версия заменит файлы и запустится сама.
    /// </summary>
    public async Task InstallUpdateAsync()
    {
        if (_engine.Update is not { } update || _engine.UpdateBusy)
            return;
        ShowToast($"Скачиваю версию {update.Version}…");
        var dir = await _engine.DownloadUpdateAsync();
        if (dir is null)
        {
            ShowToast(_engine.UpdateStatus);
            return;
        }
        ShowToast("Устанавливаю — программа перезапустится сама через минуту");
        await Task.Delay(1500);
        await ((App)Application.Current).InstallUpdateAsync(dir);
    }

    /// <summary>Кнопка чуть «вдавливается» вниз и возвращается.</summary>
    private static void Press(TranslateTransform shift)
    {
        var bounce = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(320) };
        bounce.KeyFrames.Add(new EasingDoubleKeyFrame(2, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(80))));
        bounce.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(320)),
            new CubicEase { EasingMode = EasingMode.EaseOut }));
        shift.BeginAnimation(TranslateTransform.YProperty, bounce);
    }

    // ---------- Telegram и ключ ----------

    /// <summary>Строка на плитке Telegram: подключить к прокси, перезапустить прокси или открыть страницу Telegram.</summary>
    private async Task TelegramActionAsync()
    {
        switch (_engine.Look(Service.Telegram))
        {
            case ServiceLook.NotWorking:
                ShowToast("Перезапускаю прокси Telegram…");
                await _engine.RestartTelegramAsync();
                ConnectTelegram();
                break;
            case ServiceLook.NeedsConnect or ServiceLook.AppClosed:
                ConnectTelegram();
                break;
            default:
                Select("telegram");
                break;
        }
    }

    private void ConnectTelegram()
    {
        try
        {
            _engine.Telegram.OpenInTelegram();
            ShowToast("Telegram спросит «Подключить прокси?» — нажми «Подключить»");
            // Через пару секунд Telegram подключится — проверим, чтобы плитка позеленела
            _ = Task.Delay(TimeSpan.FromSeconds(8)).ContinueWith(_ => _engine.CheckNowAsync());
        }
        catch (Exception ex)
        {
            ShowToast($"Не удалось открыть Telegram: {ex.Message}");
        }
    }

    private async void PasteKey()
    {
        string text;
        try
        {
            text = Clipboard.ContainsText() ? Clipboard.GetText() : "";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            ShowToast("Буфер обмена занят другой программой — попробуй ещё раз");
            return;
        }
        if (string.IsNullOrWhiteSpace(text))
        {
            ShowToast("Сначала скопируй ключ (vpn://…) или ссылку на подписку (https://…)");
            return;
        }
        ShowToast("Проверяю…");
        try
        {
            var saved = await _engine.SaveKeyAsync(text);
            try
            {
                Clipboard.Clear();
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
            }
            ShowToast(saved);
            Refresh();
        }
        catch (KeyParseException ex)
        {
            ShowToast(ex.Message);
        }
        catch (Exception ex)
        {
            CrashLog.Write("вставка ключа с главной", ex);
            ShowToast($"Не получилось: {ex.Message}");
        }
    }

    // ---------- Окно ----------

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>Крестик не выключает программу, а прячет окно в трей.</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (((App)Application.Current).IsExiting)
            return;
        e.Cancel = true;
        Hide();
        ((App)Application.Current).Tray.ShowHiddenHint();
    }

    public void ShowToast(string text)
    {
        ToastText.Text = text;
        var fade = new DoubleAnimationUsingKeyFrames();
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(200))));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(4.5))));
        fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(5))));
        Toast.BeginAnimation(OpacityProperty, fade);
        ToastShift.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(16, 0, TimeSpan.FromMilliseconds(320)) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.5 } });
    }

    /// <summary>Кнопка-картинка: включено — цветная, выключено — приглушённая копия.</summary>
    private void PaintPower(bool on)
    {
        if (_painted == on)
            return;
        _painted = on;
        PowerButton.ApplyTemplate();
        if (PowerButton.Template.FindName("Plate", PowerButton) is Image plate)
            plate.Source = new BitmapImage(new Uri($"pack://application:,,,/FiolKid;component/Assets/winter/button-{(on ? "on" : "off")}.png"));
    }

    /// <summary>Плитки появляются по очереди, снизу вверх.</summary>
    private void AnimateCardsIn()
    {
        var cards = new FrameworkElement[] { YouTubeCard, DiscordCard, TelegramCard, AiCard };
        for (var i = 0; i < cards.Length; i++)
        {
            var card = cards[i];
            var shift = new TranslateTransform(0, 18);
            card.RenderTransform = shift;
            card.Opacity = 0;
            var delay = TimeSpan.FromMilliseconds(120 + i * 70);
            card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(300)) { BeginTime = delay });
            shift.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(18, 0, TimeSpan.FromMilliseconds(380)) { BeginTime = delay, EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }
    }

    /// <summary>Огонёк справа на кнопке мягко загорается и гаснет.</summary>
    private Storyboard BuildBlink()
    {
        ButtonLight.Fill = new SolidColorBrush(Color.FromRgb(0xB3, 0xC8, 0xAC));
        var board = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };
        var blink = new DoubleAnimation(0.2, 1, TimeSpan.FromSeconds(0.8))
        {
            AutoReverse = true,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        Storyboard.SetTarget(blink, ButtonLight);
        Storyboard.SetTargetProperty(blink, new PropertyPath(OpacityProperty));
        board.Children.Add(blink);
        return board;
    }
}
