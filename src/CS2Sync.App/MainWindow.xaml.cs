using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CS2Sync.Core;
using CS2Sync.Core.Backups;
using CS2Sync.Core.Update;
using CS2Sync.Core.Config;
using CS2Sync.Core.Model;
using CS2Sync.Core.Scanning;
using CS2Sync.Core.Stats;
using CS2Sync.Core.Storage;
using CS2Sync.Core.Sync;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using static CS2Sync.App.Loc;
using SymbolIcon = Wpf.Ui.Controls.SymbolIcon;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;

namespace CS2Sync.App;

enum AlertKind { Info, Question, Warning, Error, Success }

public partial class MainWindow : Wpf.Ui.Controls.FluentWindow
{
    readonly ConfigStore _cfgStore = new(AppPaths.ConfigFile, Dpapi.Protect, Dpapi.Unprotect);
    readonly DispatcherTimer _gameTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    readonly Dictionary<string, CheckBox> _scopeBoxes = [];
    /// <summary>--screenshot 模式(CI 用):不弹任何对话框。</summary>
    readonly bool _headless = App.ScreenshotDir != null;
    AppConfig _cfg;
    CancellationTokenSource? _cts;
    bool _busy;
    bool _gameWasRunning;
    bool _syncAfterExit;
    bool _lastStatusOk;
    bool _closeConfirmed;
    TaskCompletionSource<int>? _dialog;
    System.Windows.Forms.NotifyIcon? _tray;
    bool _reallyExit;
    bool _initDone;
    bool _trayHintShown;
    bool _steamLaunchActive;
    int _retryAttempt;
    DispatcherTimer? _retryTimer;
    Exception? _lastError;
    DateTime _lastSnapshotUtc = DateTime.MinValue;
    int _idleTicks;
    /// <summary>连续几次(每次 5 秒)看不到游戏进程才算退出:游戏内重启、启动器交接时会有短暂空窗。</summary>
    const int ExitConfirmTicks = 3;
    int _gameMissTicks;
    readonly PlayLog _playLog = new(Path.Combine(AppPaths.Root, "playtime.json"));
    string? _playKey;
    DateTime _playStartUtc;
    int _playTicks;
    string? _notifiedHead;
    UpdateInfo? _pendingUpdate;
    static readonly int[] RetryMinutes = [1, 3, 10, 30, 60];
    static string LockFile => Path.Combine(AppPaths.Root, "sync.lock");
    int _dialogCancel = -1;
    DispatcherTimer? _toastTimer;

    sealed record BackupRow(string Dir, string Time, string Kind, string Detail, string BadgeKey, SymbolRegular BadgeSymbol)
    {
        public Brush BadgeBrush => (Brush)Application.Current.FindResource(BadgeKey);
    }

    sealed record HistoryRow(string Id, string Time, string Device, string Kind, string Detail,
        string BadgeKey, SymbolRegular BadgeSymbol, Visibility CurrentVisibility)
    {
        public Brush BadgeBrush => (Brush)Application.Current.FindResource(BadgeKey);
    }

    static readonly Dictionary<string, (string Brush, SymbolRegular Icon)> ScopeLook = new()
    {
        ["saves"] = ("Blue", SymbolRegular.BuildingMultiple24),
        ["maps"] = ("Green", SymbolRegular.Map24),
        ["mods_pdx"] = ("Purple", SymbolRegular.PuzzlePiece24),
        ["mods_local"] = ("Indigo", SymbolRegular.Folder24),
        ["mods_settings"] = ("Orange", SymbolRegular.Wrench24),
        ["game_settings"] = ("Gray", SymbolRegular.Settings24),
    };

    public MainWindow()
    {
        InitializeComponent();
        _cfg = _cfgStore.Load();
        foreach (var s in Scopes.All)
        {
            ScopePanel.Children.Add(MakeScopeRow(s));
            ScopePanel.Children.Add(new Border { Style = (Style)FindResource("RowSeparator"), Margin = new Thickness(52, 0, 0, 0) });
        }
        VersionText.Text = L("版本 ") + App.DisplayVersion;
        LoadSettingsToUi();
        _gameTimer.Tick += GameTimer_Tick;
        Application.Current.SessionEnding += OnSessionEnding;
        Activated += Window_Activated;
        ApplyBackdrop();
        ApplyTheme();
        SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;
        foreach (var preset in WebDavStore.Presets)
        {
            var b = new Button { Content = L(preset.Name), Style = (Style)FindResource("MacButton"), Height = 26, Margin = new Thickness(0, 0, 6, 6), ToolTip = L(preset.Hint) };
            b.Click += (_, _) =>
            {
                WebDavUrl.Text = preset.UrlTemplate;
                WebDavHint.Text = F("{0}：{1}", L(preset.Name), L(preset.Hint));
                WebDavUrl.Focus();
            };
            WebDavPresets.Children.Add(b);
        }
        LaunchOption.Text = $"\"{Environment.ProcessPath}\" --steam-launch %command%";
        AboutVersion.Text = F("天际存档箱 v{0}", Updater.Current.ToString(3));
        if (!_headless && App.SteamLaunch == null) CreateTray();
        Closed += (_, _) =>
        {
            SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
            _tray?.Dispose();
            Application.Current.Shutdown();
        };
    }

    // ───────────── 托盘 ─────────────

    void CreateTray()
    {
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add(L("打开主界面"), null, (_, _) => ShowFromTray());
        menu.Items.Add(L("立即同步"), null, async (_, _) => await SyncAsync(SyncMode.Auto));
        menu.Items.Add(L("同步并启动游戏"), null, (_, _) => BtnLaunch_Click(this, new RoutedEventArgs()));
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add(L("退出"), null, (_, _) => ExitApp());
        _tray = new System.Windows.Forms.NotifyIcon
        {
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!),
            Text = L("天际存档箱"),
            Visible = true,
            ContextMenuStrip = menu,
        };
        _tray.DoubleClick += (_, _) => ShowFromTray();
    }

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
    }

    /// <summary>开机自启:不显示窗口,只在托盘里跑。</summary>
    public async void StartInTray()
    {
        await InitOnceAsync();
        TrimSoon();
    }

    /// <summary>窗口不可见时释放内存;稍等片刻让最后一帧渲染与收尾工作先完成。</summary>
    async void TrimSoon()
    {
        await Task.Delay(TimeSpan.FromSeconds(3));
        if (!IsVisible && !_busy) MemoryTrim.Trim();
    }

    /// <summary>
    /// 关机/注销:同步进行中就请求 Windows 暂缓(关机界面显示 <see cref="ShutdownGuard"/> 登记的原因),
    /// 同步结束时撤销登记;没在同步就正常退出。
    /// </summary>
    void OnSessionEnding(object? sender, SessionEndingCancelEventArgs e)
    {
        if (_playKey != null) TryPlayLog(() => _playLog.Seen(_playKey, _playStartUtc, DateTime.UtcNow));
        if (_busy)
        {
            e.Cancel = true;
            Log(L("系统正在关机/注销，等当前同步完成"));
            return;
        }
        _reallyExit = true;
        _closeConfirmed = true;
    }

    /// <summary>新构建启动并要求接管:同步进行中则等它结束再退出。</summary>
    public async void ExitForNewerBuild()
    {
        Log(L("检测到新版本启动，本实例退出并由新版本接管"));
        while (_busy) await Task.Delay(500);
        _reallyExit = true;
        _closeConfirmed = true;
        Close();
    }

    void ExitApp()
    {
        _reallyExit = true;
        if (_busy) ShowFromTray();
        Close();
    }

    /// <summary>窗口在前台时用顶部 HUD,缩在托盘时用系统通知气泡。</summary>
    void Notify(string title, string text, AlertKind kind = AlertKind.Info)
    {
        if ((IsVisible && IsActive) || _tray == null)
        {
            Toast(text, kind);
            return;
        }
        var icon = kind switch
        {
            AlertKind.Error => System.Windows.Forms.ToolTipIcon.Error,
            AlertKind.Warning => System.Windows.Forms.ToolTipIcon.Warning,
            _ => System.Windows.Forms.ToolTipIcon.Info,
        };
        _tray.ShowBalloonTip(6000, title, text, icon);
    }

    Brush Res(string key) => (Brush)FindResource(key);

    // ───────────── 外观:浅色 / 深色 / 跟随系统 ─────────────

    bool _isDark;

    static bool SystemPrefersDark()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
    }

    void ApplyTheme()
    {
        var dark = _cfg.Theme == "dark" || (_cfg.Theme != "light" && SystemPrefersDark());
        var dicts = Application.Current.Resources.MergedDictionaries;
        var palette = new ResourceDictionary { Source = new Uri($"pack://application:,,,/Themes/{(dark ? "Dark" : "Light")}.xaml") };
        var idx = dicts.ToList().FindIndex(d => d.Source?.OriginalString.Contains("Themes/") == true);
        if (idx >= 0) dicts[idx] = palette;
        else dicts.Add(palette);
        ApplicationThemeManager.Apply(dark ? ApplicationTheme.Dark : ApplicationTheme.Light, WindowBackdropType, updateAccent: false);
        _isDark = dark;
        // 行模板里的徽章颜色是绑定时取的,重新赋一次让它们换色
        if (HistoryList.ItemsSource is IEnumerable<HistoryRow> h) HistoryList.ItemsSource = h.ToList();
        if (BackupList.ItemsSource is IEnumerable<BackupRow> b) BackupList.ItemsSource = b.ToList();
    }

    void OnSystemPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category == UserPreferenceCategory.General && _cfg.Theme == "system")
            Dispatcher.BeginInvoke(ApplyTheme);
    }

    void Theme_Checked(object sender, RoutedEventArgs e)
    {
        if (RbThemeDark == null || RbThemeLight == null || !IsInitialized) return;
        var theme = RbThemeDark.IsChecked == true ? "dark" : RbThemeLight.IsChecked == true ? "light" : "system";
        if (theme == _cfg.Theme) return;
        _cfg.Theme = theme;
        _cfgStore.Save(_cfg);
        ApplyTheme();
        _ = PushProfileAsync(quiet: true);
    }

    async void Lang_Checked(object sender, RoutedEventArgs e)
    {
        if (RbLangEn == null || RbLangZh == null || !IsInitialized || !_initDone) return;
        var lang = RbLangEn.IsChecked == true ? "en" : "zh";
        if (lang == _cfg.Language) return;
        _cfg.Language = lang;
        _cfgStore.Save(_cfg);
        if (await AlertAsync(L("重启以切换语言？"), L("界面语言会在重启后生效。"), [L("以后再说"), L("立即重启")], primary: 1, cancel: 0,
                kind: AlertKind.Question) != 1 || _busy)
            return;
        App.ReleaseInstance();
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true });
        _reallyExit = true;
        _closeConfirmed = true;
        Close();
    }

    /// <summary>Win11 22H2+ 用系统 Acrylic 做 macOS 式磨砂侧栏;其余情况(含 CI 截图,DWM 背景截不到)保持纯色。</summary>
    void ApplyBackdrop()
    {
        if (_headless || Environment.OSVersion.Version.Build < 22621) return;
        WindowBackdropType = Wpf.Ui.Controls.WindowBackdropType.Acrylic;
        Sidebar.SetResourceReference(Border.BackgroundProperty, "SidebarGlass");
    }

    // ───────────── 窗口:交通灯与拖动 ─────────────

    void DragArea_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleZoom();
            return;
        }
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    void ToggleZoom() => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
    void BtnMinimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    void BtnZoom_Click(object sender, RoutedEventArgs e) => ToggleZoom();

    async void Window_Loaded(object sender, RoutedEventArgs e) => await InitOnceAsync();

    async Task InitOnceAsync()
    {
        if (_initDone) return;
        _initDone = true;
        _lastActivatedRefresh = DateTime.UtcNow; // 启动流程自己会拉配置、刷新状态
        ApplyTheme(); // 窗口句柄就绪后再应用一次,让 WPF-UI 设置标题栏/背景的深浅色
        Log(F("配置文件：{0}", _cfgStore.File));
        var game = GameInfo.Find();
        TryPlayLog(() => _playLog.RecoverStale(game != null));
        if (game != null) TrackPlay(game);
        _gameWasRunning = game != null;
        UpdateGameStatus(_gameWasRunning);
        _gameTimer.Start();
        await RefreshStatusAsync();
        // 由旧版本自动更新启动:界面起来了、能读配置和云端状态,告诉旧版本不用回滚
        if (App.UpdateFromPid is { } oldPid)
        {
            Updater.SignalStarted(oldPid);
            Log(F("已更新到 v{0}", Updater.Current.ToString(3)));
        }
        if (App.ScreenshotDir != null)
        {
            await CaptureScreenshotsAsync(App.ScreenshotDir);
            return;
        }
        if (CloudActive)
        {
            try
            {
                await PullProfileAsync(interactive: false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (ex is CS2Sync.Core.Account.AccountException { Unauthorized: true }) HandleUnauthorized();
                else Log(F("拉取云端配置失败：{0}", ex.Message));
            }
            _ = ReportDeviceAsync();
        }
        if (App.SteamLaunch is { } cmd)
        {
            await SteamLaunchFlowAsync(cmd);
            return;
        }
        // exe 可能被换了位置或改了名(如 CS2CloudSync.exe → SkyVault.exe):按当前路径重写开机自启
        if (_cfg.AutoStart)
        {
            try { AutoStart.Apply(true); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        }
        if (_cfg.AutoCheckUpdate && (_cfg.LastUpdateCheckUtc is not { } last || DateTime.UtcNow - last > TimeSpan.FromHours(20)))
            _ = CheckUpdateAsync(silent: true);
    }

    async void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_reallyExit && _tray != null && _cfg.CloseToTray)
        {
            e.Cancel = true;
            Hide();
            TrimSoon();
            if (!_trayHintShown)
            {
                _trayHintShown = true;
                _tray.ShowBalloonTip(5000, L("仍在后台运行"), L("退出游戏后会自动同步。右键托盘图标可以退出程序。"), System.Windows.Forms.ToolTipIcon.Info);
            }
            return;
        }
        if (!_busy || _closeConfirmed)
        {
            _cts?.Cancel();
            return;
        }
        e.Cancel = true;
        if (await ConfirmAsync(L("正在同步，确定要退出吗？"), L("未完成的同步不会损坏数据，下次打开会重新继续。"), L("退出"), AlertKind.Warning))
        {
            _closeConfirmed = true;
            _cts?.Cancel();
            Close();
        }
    }

    // ───────────── macOS 风格 Alert ─────────────

    Task<int> AlertAsync(string title, string message, string[] buttons, int primary = 0, int cancel = -1,
        AlertKind kind = AlertKind.Info, UIElement? extra = null, double width = 380)
    {
        CloseDialog(_dialogCancel);
        if (!IsVisible && !_headless) ShowFromTray();
        DialogTitle.Text = title;
        DialogMessage.Text = message;
        DialogMessage.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        DialogExtra.Content = extra;
        DialogExtra.Visibility = extra == null ? Visibility.Collapsed : Visibility.Visible;
        DialogCard.Width = width;
        var (brush, icon) = Look(kind);
        DialogBadge.SetResourceReference(Border.BackgroundProperty, brush);
        DialogBadgeIcon.Symbol = icon;

        // 两个按钮并排(主按钮在右),三个以上竖排(主按钮在上) —— 与 macOS 一致
        Panel host = buttons.Length <= 2 ? new UniformGrid { Rows = 1 } : new StackPanel();
        var order = Enumerable.Range(0, buttons.Length).ToList();
        if (buttons.Length <= 2) order = [.. order.OrderBy(i => i == primary ? 1 : 0)];
        else order = [.. order.OrderBy(i => i == primary ? 0 : 1)];
        foreach (var i in order)
        {
            var b = new Button
            {
                Content = buttons[i],
                Style = (Style)FindResource(i == primary ? "MacPrimary" : "MacButton"),
                Margin = new Thickness(4, 3, 4, 3),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                IsDefault = i == primary,
                IsCancel = i == cancel,
            };
            var index = i;
            b.Click += (_, _) => CloseDialog(index);
            host.Children.Add(b);
        }
        DialogButtons.Children.Clear();
        DialogButtons.Children.Add(host);

        _dialog = new TaskCompletionSource<int>();
        _dialogCancel = cancel;
        DialogLayer.Visibility = Visibility.Visible;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        DialogLayer.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)));
        DialogScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.94, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        DialogScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.94, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        return _dialog.Task;
    }

    void CloseDialog(int result)
    {
        var pending = _dialog;
        _dialog = null;
        DialogLayer.Visibility = Visibility.Collapsed;
        DialogExtra.Content = null;
        pending?.TrySetResult(result);
    }

    async Task<bool> ConfirmAsync(string title, string message, string? ok = null, AlertKind kind = AlertKind.Question)
    {
        if (_headless) return true;
        ok ??= L("继续");
        return await AlertAsync(title, message, [L("取消"), ok], primary: 1, cancel: 0, kind: kind) == 1;
    }

    Task NotifyAsync(string title, string message, AlertKind kind) =>
        _headless ? Task.CompletedTask : AlertAsync(title, message, [L("好")], primary: 0, cancel: 0, kind: kind);

    (string Brush, SymbolRegular Icon) Look(AlertKind kind) => kind switch
    {
        AlertKind.Success => ("Green", SymbolRegular.CheckmarkCircle24),
        AlertKind.Error => ("Red", SymbolRegular.ErrorCircle24),
        AlertKind.Warning => ("Orange", SymbolRegular.Warning24),
        AlertKind.Question => ("Blue", SymbolRegular.QuestionCircle24),
        _ => ("Blue", SymbolRegular.Info24),
    };

    async Task<ConflictChoice?> AskConflictAsync(IReadOnlyList<Conflict> conflicts)
    {
        var list = new StackPanel();
        foreach (var c in conflicts.Take(50))
        {
            var row = new StackPanel { Margin = new Thickness(0, 4, 0, 4) };
            row.Children.Add(new TextBlock
            {
                Text = c.Path,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                FontSize = 11.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = c.Path,
            });
            row.Children.Add(new TextBlock
            {
                Text = F("本机 {0}　·　云端 {1}", Describe(c.Local), Describe(c.Remote)),
                Style = (Style)FindResource("Caption"),
                Margin = new Thickness(0, 2, 0, 0),
            });
            list.Children.Add(row);
        }
        if (conflicts.Count > 50)
            list.Children.Add(new TextBlock { Text = F("…另有 {0} 个", conflicts.Count - 50), Style = (Style)FindResource("Caption") });
        var extra = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 6, 12, 6),
            Child = new ScrollViewer { Content = list, MaxHeight = 170, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
        };
        extra.SetResourceReference(Border.BackgroundProperty, "Fill");
        var r = await AlertAsync(F("{0} 个文件两边都改过", conflicts.Count),
            L("这些文件在本机和另一台电脑上都被修改了。选择处理方式（对全部冲突生效）："),
            [L("两者都保留"), L("使用本机版本"), L("使用云端版本"), L("取消同步")], primary: 0, cancel: 3,
            kind: AlertKind.Warning, extra: extra, width: 460);
        return r switch
        {
            0 => ConflictChoice.KeepBoth,
            1 => ConflictChoice.KeepLocal,
            2 => ConflictChoice.KeepRemote,
            _ => null,
        };
    }

    static string Describe(FileEntry? e) =>
        e == null ? L("已删除") : $"{e.MTimeUtc.ToLocalTime():MM-dd HH:mm} {Fmt.Size(e.Size)}";

    // ───────────── HUD 提示 ─────────────

    void Toast(string text, AlertKind kind = AlertKind.Success)
    {
        var (brush, icon) = Look(kind);
        ToastIcon.Symbol = icon;
        ToastIcon.SetResourceReference(ForegroundProperty, brush);
        ToastText.Text = text;
        ToastHost.Visibility = Visibility.Visible;
        ToastHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
        ToastShift.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(-14, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        _toastTimer?.Stop();
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer?.Stop();
            var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(220));
            fade.Completed += (_, _) => ToastHost.Visibility = Visibility.Collapsed;
            ToastHost.BeginAnimation(OpacityProperty, fade);
        };
        _toastTimer.Start();
    }

    // ───────────── CI 截图 ─────────────

    /// <summary>CI 里用:跑一次同步,把各页面和一个冲突对话框渲染成 PNG,然后退出。</summary>
    async Task CaptureScreenshotsAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        await SyncAsync(SyncMode.Auto, confirmDestructive: false);
        await TakeSnapshotAsync(L("演示快照"), TimeSpan.Zero);
        await Task.Delay(400);
        Snap(dir, "home");
        AccountPopup.IsOpen = true;
        await Task.Delay(400);
        Snap(dir, "account-menu", (FrameworkElement)AccountPopup.Child);
        AccountPopup.IsOpen = false;
        var login = ShowLoginDialogAsync();
        await Task.Delay(400);
        Snap(dir, "login");
        CloseDialog(-1);
        await login;
        await LoadHistoryAsync();
        ShowDemoNotes();
        foreach (var (nav, name) in new[] { (NavHistory, "history"), (NavBackups, "backups"), (NavNotes, "notes"), (NavSettings, "settings") })
        {
            nav.IsChecked = true;
            await Task.Delay(400);
            Snap(dir, name);
        }
        NavHome.IsChecked = true;
        var demo = new List<Conflict>
        {
            new("Saves/76561198000000000/Metropolis.cok", null,
                new FileEntry("Saves/76561198000000000/Metropolis.cok", "a", 312_000_000, DateTime.UtcNow.AddHours(-1).Ticks),
                new FileEntry("Saves/76561198000000000/Metropolis.cok", "b", 309_500_000, DateTime.UtcNow.AddHours(-3).Ticks)),
            new("Saves/76561198000000000/Riverside.cok", null,
                new FileEntry("Saves/76561198000000000/Riverside.cok", "c", 120_000_000, DateTime.UtcNow.AddDays(-1).Ticks), null),
        };
        var pending = AskConflictAsync(demo);
        await Task.Delay(500);
        Snap(dir, "dialog");
        CloseDialog(-1);
        await pending;

        _cfg.Theme = "dark";
        ApplyTheme();
        await Task.Delay(400);
        Snap(dir, "home-dark");
        NavSettings.IsChecked = true;
        await Task.Delay(400);
        Snap(dir, "settings-dark");
        NavHome.IsChecked = true;
        pending = AskConflictAsync(demo);
        await Task.Delay(500);
        Snap(dir, "dialog-dark");
        CloseDialog(-1);
        await pending;
        File.Copy(AppPaths.LogFile, Path.Combine(dir, "sync.log"), overwrite: true);
        var before = MemoryTrim.Report();
        MemoryTrim.Trim();
        await Task.Delay(500);
        File.WriteAllText(Path.Combine(dir, "memory.txt"), $"after-screens: {before}\nafter-trim:    {MemoryTrim.Report()}\n");
        _closeConfirmed = true;
        Close();
    }

    void Snap(string dir, string name, FrameworkElement? element = null)
    {
        Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        var root = element ?? (FrameworkElement)Content;
        var bmp = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(root);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(Path.Combine(dir, name + ".png"));
        enc.Save(fs);
    }

    // ───────────── 设置页:同步范围行 ─────────────

    Border MakeScopeRow(SyncScope s)
    {
        var toggle = new CheckBox { Style = (Style)FindResource("Switch") };
        _scopeBoxes[s.Id] = toggle;
        DockPanel.SetDock(toggle, Dock.Right);

        var (brush, icon) = ScopeLook.TryGetValue(s.Id, out var look) ? look : ("Gray", SymbolRegular.Document24);
        var badge = new Border
        {
            Style = (Style)FindResource("Badge"),
            Margin = new Thickness(0, 0, 12, 0),
            Child = new SymbolIcon { Symbol = icon, Filled = true, FontSize = 14, Foreground = Brushes.White },
        };
        badge.SetResourceReference(Border.BackgroundProperty, brush);
        DockPanel.SetDock(badge, Dock.Left);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = L(s.Name), Style = (Style)FindResource("RowTitle") });
        text.Children.Add(new TextBlock { Text = L(s.Description), Style = (Style)FindResource("RowDesc") });
        var patterns = new TextBlock
        {
            Text = string.Join("   ", s.Includes),
            FontFamily = (FontFamily)FindResource("MonoFont"),
            FontSize = 11,
            Margin = new Thickness(0, 3, 0, 0),
        };
        patterns.SetResourceReference(TextBlock.ForegroundProperty, "Tertiary");
        text.Children.Add(patterns);

        var dock = new DockPanel();
        dock.Children.Add(toggle);
        dock.Children.Add(badge);
        dock.Children.Add(text);
        return new Border { Style = (Style)FindResource("GroupRow"), Child = dock };
    }

    void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PageHome == null || PageHistory == null || PageSettings == null || PageBackups == null || PageNotes == null) return; // InitializeComponent 期间
        PageHome.Visibility = NavHome.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageHistory.Visibility = NavHistory.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageBackups.Visibility = NavBackups.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageNotes.Visibility = NavNotes.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (NavBackups.IsChecked == true) LoadBackups();
        if (_headless)
        {
            // 截图模式:数据已预先准备好,别在截图时再触发加载
            if (NavHistory.IsChecked == true && HistoryList.ItemsSource == null && !_busy) _ = LoadHistoryAsync();
            return;
        }
        if (!_initDone) return;
        // 每次进入页面都拉最新数据,不必再手动点「刷新」
        if (NavHome.IsChecked == true && !_busy) _ = RefreshStatusAsync();
        if (NavHistory.IsChecked == true && !_busy) _ = LoadHistoryAsync();
        if (NavNotes.IsChecked == true) _ = LoadNotesAsync();
        if (NavSettings.IsChecked == true) _ = PullProfileQuietAsync();
    }

    DateTime _lastActivatedRefresh = DateTime.MinValue;

    /// <summary>窗口从后台/托盘回到前台时刷新当前页(至多每 30 秒一次),其他设备或网页后台的改动能及时显示。</summary>
    void Window_Activated(object? sender, EventArgs e)
    {
        if (!_initDone || _headless || (DateTime.UtcNow - _lastActivatedRefresh).TotalSeconds < 30) return;
        _lastActivatedRefresh = DateTime.UtcNow;
        if (NavSettings.IsChecked != true) _ = PullProfileQuietAsync(); // 设置页在 Nav_Checked 里拉
        Nav_Checked(this, new RoutedEventArgs());
    }

    /// <summary>后台拉取云端配置,失败只记日志。</summary>
    async Task PullProfileQuietAsync()
    {
        try
        {
            await PullProfileAsync(interactive: false);
        }
        catch (CS2Sync.Core.Account.AccountException ex) when (ex.Unauthorized)
        {
            HandleUnauthorized();
        }
        catch (Exception ex) when (ex is CS2Sync.Core.Account.AccountException or HttpRequestException or TaskCanceledException
                                       or System.Security.Cryptography.CryptographicException)
        {
            Log(F("拉取云端配置失败：{0}", ex.Message));
        }
    }

    // ───────────── 日志与进度 ─────────────

    void Log(string msg)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {msg}";
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => AppendLog(line));
            return;
        }
        AppendLog(line);
    }

    void AppendLog(string line)
    {
        LogBox.AppendText(line + Environment.NewLine);
        LogBox.ScrollToEnd();
        try
        {
            Directory.CreateDirectory(AppPaths.Root);
            File.AppendAllText(AppPaths.LogFile, $"{DateTime.Now:yyyy-MM-dd} {line}{Environment.NewLine}");
        }
        catch (IOException)
        {
        }
    }

    IProgress<SyncProgress> MakeProgress()
    {
        var last = DateTime.MinValue;
        return new Progress<SyncProgress>(p =>
        {
            // 几万个小文件时别把 UI 线程刷爆
            var now = DateTime.UtcNow;
            if (p.Done < p.Total && (now - last).TotalMilliseconds < 100) return;
            last = now;
            var frac = p.Total > 0 ? Math.Clamp((double)p.Done / p.Total, 0, 1) : 0;
            Bar.Value = frac;
            ProgressPct.Text = p.Total > 0 ? $"{frac:P0}" : "";
            var amount = p.Stage is "上传" or "下载" ? $"{Fmt.Size(p.Done)} / {Fmt.Size(p.Total)}" : $"{p.Done} / {p.Total}";
            ProgressText.Text = $"{L(p.Stage)} · {amount} · {p.Item}";
        });
    }

    // ───────────── 通用执行框架 ─────────────

    (string Text, string BrushKey, SymbolRegular Icon)? _stateBeforeBusy;
    string _stateBrushKey = "Gray";

    void SetBusy(bool busy, string title = "")
    {
        _busy = busy;
        if (!_headless)
        {
            if (busy) ShutdownGuard.Block(this, F("天际存档箱正在{0}，请稍候", title));
            else ShutdownGuard.Release(this);
        }
        if (!busy && !IsVisible) TrimSoon();
        foreach (var b in new[] { BtnSync, BtnLaunch, BtnPreview, BtnUpload, BtnDownload, BtnHistoryRefresh, BtnGc, BtnVerify, BtnSave, BtnTest, BtnImport, BtnCheckUpdate })
            b.IsEnabled = !busy;
        HistoryList.IsEnabled = !busy;
        BackupList.IsEnabled = !busy;
        BtnCancel.IsEnabled = busy;
        if (busy)
        {
            _stateBeforeBusy = (StatState.Text, _stateBrushKey, StateIcon.Symbol);
            SetState(F("正在{0}…", title), "Blue", SymbolRegular.ArrowSync24);
        }
        else
        {
            // 操作结束先恢复原状态;需要的话调用方随后会 RefreshStatusAsync 刷新成最新
            if (_stateBeforeBusy is { } prev) SetState(prev.Text, prev.BrushKey, prev.Icon);
            ProgressText.Text = L("空闲");
            ProgressPct.Text = "";
            Bar.Value = 0;
        }
    }

    IRemoteStore CreateStore() => StoreFactory.Create(_cfg);

    SyncEngine CreateEngine(IRemoteStore store) =>
        StoreFactory.CreateEngine(_cfg, store, AppPaths.Root, Log, MakeProgress());

    /// <summary>串行执行一个操作;返回是否成功。</summary>
    /// <summary>当前配置下的同步任务;第一个是存档任务(或合并任务)。</summary>
    IReadOnlyList<SyncJob> Jobs => _cfg.Jobs();

    string JobLabel(SyncJob job) => Jobs.Count > 1 ? (job.Name == "mods" ? L("Mod") : L("存档")) : "";

    string Titled(string title, SyncJob job) => JobLabel(job) is { Length: > 0 } l ? F("{0}（{1}）", title, l) : title;

    async Task<bool> RunAsync(string title, Func<SyncEngine, CancellationToken, Task> action, SyncJob? job = null)
    {
        if (_busy) return false;
        SetBusy(true, title);
        _cts = new CancellationTokenSource();
        _lastError = null;
        try
        {
            var target = job ?? Jobs[0];
            using var store = StoreFactory.Create(_cfg, target.Backend);
            var engine = StoreFactory.CreateEngine(_cfg, store, AppPaths.Root, Log, MakeProgress(), target.Filter);
            Log($"── {title} ── {store.DisplayName}");
            using var _ = await SyncLock.AcquireAsync(LockFile, () => Log(L("另一个窗口（例如 Steam 启动项）正在同步，等待它完成…")), _cts.Token);
            await action(engine, _cts.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            Log(L("已取消"));
            Toast(L("已取消"), AlertKind.Info);
        }
        catch (GameRunningException ex)
        {
            _lastError = ex;
            Log(ex.Message);
            _ = NotifyAsync(L("天际线2 正在运行"), L("请先退出游戏再同步。游戏运行时存档和 Mod 文件可能正在写入。"), AlertKind.Warning);
        }
        catch (Exception ex)
        {
            _lastError = ex;
            Log(F("✗ {0}失败：{1}", title, Explain(ex)));
            if (ex is ManifestFormatTooNewException && _pendingUpdate == null) _ = CheckUpdateAsync(silent: true);
            Trace.WriteLine(ex);
            _ = NotifyAsync(F("{0}失败", title), Explain(ex), AlertKind.Error);
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            SetBusy(false);
        }
        return false;
    }

    /// <summary>预览摘要(Core 里的摘要方法只输出中文,界面用这个)。</summary>
    static string Describe(SyncPreview pv)
    {
        var p = pv.Plan;
        var head = pv.HeadId ?? L("（无）");
        if (p.IsEmpty) return F("本地 {0} 个文件；云端最新版本 {1}。已经是同步状态。", pv.LocalCount, head);
        var text = F("本地 {0} 个文件；云端最新版本 {1}。上传 {2} 个（{3}），下载 {4} 个（{5}），删除本地 {6} 个，云端移除 {7} 个。", pv.LocalCount, head, p.Uploads.Count, Fmt.Size(p.Uploads.Sum(u => u.Size)), p.Downloads.Count, Fmt.Size(p.Downloads.Sum(d => d.Size)), p.LocalDeletes.Count, p.RemoteDeletes.Count);
        if (p.Conflicts.Count > 0) text += F("冲突 {0} 个。", p.Conflicts.Count);
        return text;
    }

    static string Describe(SyncResult r)
    {
        var text = F("完成：上传 {0} 个（{1}），下载 {2} 个（{3}），删除本地 {4} 个", r.Uploaded, Fmt.Size(r.UploadedBytes), r.Downloaded, Fmt.Size(r.DownloadedBytes), r.LocalDeleted);
        if (r.NewManifestId != null) text += F("，新版本 {0}", r.NewManifestId);
        if (r.BackupDir != null) text += F("。被替换的本地文件已备份到 {0}", r.BackupDir);
        return text;
    }

    /// <summary>已知异常给出本地化的说明,其余用原始消息。</summary>
    static string Explain(Exception ex) => ex switch
    {
        RemoteChangedException => L("同步过程中云端出现了新版本（另一台设备刚同步过），请重新同步。"),
        ManifestFormatTooNewException m => F("云端版本由更新版本的天际存档箱写入（清单格式 {0}），本程序读不懂。为了不误删文件已停止同步，请先更新本程序（设置 → 检查更新）。", m.Format),
        FileNotFoundException f when f.FileName != null => F("云端还没有 {0}：另一台电脑可能还没上传完，或本机网盘客户端还没下载完。请稍后再试。", f.FileName),
        _ => ex.Message,
    };

    void LogPlanDetails(SyncPlan plan, int max = 30)
    {
        void Section(string name, IReadOnlyCollection<string> items)
        {
            if (items.Count == 0) return;
            Log(F("  {0}（{1}）：", name, items.Count));
            foreach (var p in items.Take(max)) Log($"    {p}");
            if (items.Count > max) Log(F("    … 另有 {0} 个", items.Count - max));
        }
        Section(L("上传"), plan.Uploads.Select(u => u.Path).ToList());
        Section(L("下载"), plan.Downloads.Select(u => u.Path).ToList());
        Section(L("删除本地"), plan.LocalDeletes);
        Section(L("云端移除"), plan.RemoteDeletes);
        Section(L("冲突"), plan.Conflicts.Select(c => c.Path).ToList());
    }

    async Task<bool> SyncAsync(SyncMode mode, bool confirmDestructive = true)
    {
        var baseTitle = mode switch
        {
            SyncMode.UploadOnly => L("以本机为准上传"),
            SyncMode.DownloadOnly => L("以云端为准下载"),
            _ => L("同步"),
        };
        if (!await EnsureGameDataDirAsync(interactive: confirmDestructive)) return false;
        var ok = true;
        foreach (var job in Jobs)
        {
            ok &= await SyncJobAsync(mode, job, Titled(baseTitle, job), confirmDestructive);
            if (_lastError is GameRunningException or OperationCanceledException) break;
        }
        _ = ReportDeviceAsync();
        if (ok) ClearRetry();
        else if (mode == SyncMode.Auto && !_headless && IsRetryable(_lastError)) ScheduleRetry();
        await RefreshStatusAsync();
        return ok;
    }

    /// <summary>
    /// 新电脑还没启动过游戏时数据目录还不存在:问过用户再创建。
    /// 不自动建,是怕路径填错了在错误的位置建出目录、把存档下载到那里。
    /// </summary>
    async Task<bool> EnsureGameDataDirAsync(bool interactive)
    {
        var dir = _cfg.GameDataPath;
        // 空路径、相对路径交给同步引擎按原样报错
        if (string.IsNullOrWhiteSpace(dir) || !Path.IsPathFullyQualified(dir) || Directory.Exists(dir)) return true;
        Log(F("⚠ 游戏数据目录不存在：{0}", dir));
        if (!interactive || _headless)
        {
            Notify(L("游戏数据目录不存在"), F("{0}\n打开程序确认后再同步。", dir), AlertKind.Warning);
            return false;
        }
        if (!await ConfirmAsync(L("创建游戏数据目录？"),
                F("游戏数据目录还不存在：\n{0}\n\n新电脑还没启动过游戏时就是这样。创建后会把云端的存档下载到这里；如果路径不对，请取消并到「设置」里修改。", dir),
                L("创建并同步"), AlertKind.Warning))
        {
            Log(L("已取消（未做任何改动）"));
            return false;
        }
        try
        {
            Directory.CreateDirectory(dir);
            Log(F("已创建游戏数据目录：{0}", dir));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            await NotifyAsync(L("无法创建游戏数据目录"), ex.Message, AlertKind.Error);
            return false;
        }
    }

    Task<bool> SyncJobAsync(SyncMode mode, SyncJob job, string title, bool confirmDestructive) =>
        RunAsync(title, async (engine, ct) =>
        {
            var preview = await engine.PreviewAsync(mode, ct);
            Log(Describe(preview));
            ShowPending(preview.Plan);
            if (preview.Plan.IsEmpty)
            {
                Toast(L("已经是最新，无需同步"));
                return;
            }
            LogPlanDetails(preview.Plan);

            var plan = preview.Plan;
            if (preview.LooksLikeMassDeletion)
            {
                var detail = F("这次同步会删除本机 {0} 个文件、从云端移除 {1} 个文件，占了一大半。游戏目录被清空或换了位置时会出现这种情况。",
                    plan.LocalDeletes.Count, plan.RemoteDeletes.Count);
                if (!confirmDestructive)
                {
                    Log(L("⚠ 自动同步已暂停：要删除的文件太多，需要手动确认"));
                    Notify(L("自动同步已暂停"), detail + L("请打开程序确认后手动同步。"), AlertKind.Warning);
                    return;
                }
                if (!await ConfirmAsync(L("要删除很多文件，确定吗？"), detail + L("被删的文件在历史版本和本地备份里仍可找回。"), L("继续同步"), AlertKind.Warning))
                    return;
            }
            if (confirmDestructive && mode == SyncMode.DownloadOnly && (plan.LocalDeletes.Count > 0 || plan.Downloads.Count > 0) &&
                !await ConfirmAsync(L("用云端覆盖本机？"),
                    F("将下载 {0} 个文件、删除本机 {1} 个文件。被替换或删除的文件会先移到本地备份目录。", plan.Downloads.Count, plan.LocalDeletes.Count),
                    L("覆盖本机"), AlertKind.Warning))
                return;
            if (confirmDestructive && mode == SyncMode.UploadOnly && plan.RemoteDeletes.Count > 0 &&
                !await ConfirmAsync(L("用本机覆盖云端？"),
                    F("云端会移除 {0} 个本机没有的文件（历史版本里仍可恢复）。", plan.RemoteDeletes.Count),
                    L("覆盖云端"), AlertKind.Warning))
                return;

            ConflictChoice? choice = null;
            if (plan.Conflicts.Count > 0)
            {
                choice = _headless ? ConflictChoice.KeepBoth : await AskConflictAsync(plan.Conflicts);
                if (choice == null)
                {
                    Log(L("已取消（未做任何改动）"));
                    Toast(L("已取消，未做任何改动"), AlertKind.Info);
                    return;
                }
            }
            var result = await engine.ExecuteAsync(preview, choice, ct);
            Log("✓ " + Describe(result));
            StripPending.Text = L("待处理：0");
            Notify(L("同步完成"), (JobLabel(job) is { Length: > 0 } l ? l + " · " : "") +
                  F("同步完成 · 上传 {0} · 下载 {1}", result.Uploaded, result.Downloaded) +
                  (result.LocalDeleted > 0 ? F(" · 删除 {0}", result.LocalDeleted) : ""), AlertKind.Success);
            EnforceBackupLimits();
        }, job);

    // ───────────── 失败自动重试 ─────────────

    static bool IsRetryable(Exception? e) => e switch
    {
        null or GameRunningException or ManifestFormatTooNewException or InvalidDataException or ArgumentException or InvalidOperationException => false,
        IOException or HttpRequestException or TimeoutException or RemoteChangedException => true,
        _ => e.GetType().FullName?.StartsWith("Amazon.", StringComparison.Ordinal) == true,
    };

    void ScheduleRetry()
    {
        if (_retryAttempt >= RetryMinutes.Length)
        {
            RetryText.Text = L("自动重试已停止");
            RetryPill.Visibility = Visibility.Visible;
            Notify(L("同步一直失败"), L("已经自动重试 5 次仍未成功，请打开程序查看原因。"), AlertKind.Error);
            return;
        }
        var minutes = RetryMinutes[_retryAttempt];
        RetryText.Text = F("{0} 分钟后自动重试（{1}/{2}）", minutes, _retryAttempt + 1, RetryMinutes.Length);
        RetryPill.Visibility = Visibility.Visible;
        Log(F("将在 {0} 分钟后自动重试同步", minutes));
        _retryTimer?.Stop();
        _retryTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(minutes) };
        _retryTimer.Tick += async (_, _) =>
        {
            _retryTimer?.Stop();
            if (GameInfo.IsRunning())
            {
                ClearRetry(); // 游戏退出时本来就会同步
                return;
            }
            if (_busy)
            {
                ScheduleRetry();
                return;
            }
            _retryAttempt++;
            await SyncAsync(SyncMode.Auto, confirmDestructive: false);
        };
        _retryTimer.Start();
    }

    void ClearRetry()
    {
        _retryTimer?.Stop();
        _retryAttempt = 0;
        RetryPill.Visibility = Visibility.Collapsed;
    }

    // ───────────── 游戏中快照 / 启动检测 / Steam 启动项 ─────────────

    async Task TakeSnapshotAsync(string reason, TimeSpan stableFor)
    {
        try
        {
            var dir = await new SnapshotService(AppPaths.Root, _cfg.GameDataPath)
                .TakeAsync(reason, stableFor, DateTime.UtcNow, CancellationToken.None);
            if (dir == null) return;
            Log(F("已拍存档快照（{0}）：{1}", reason, Path.GetFileName(dir)));
            EnforceBackupLimits();
            if (PageBackups.Visibility == Visibility.Visible) LoadBackups();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log(F("存档快照失败：{0}", ex.Message));
        }
    }

    void EnforceBackupLimits()
    {
        try
        {
            LocalBackups.EnforceLimits(AppPaths.Root, _cfg.LocalBackupKeep, (long)_cfg.LocalBackupMaxGB * 1024 * 1024 * 1024);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log(F("清理本地备份失败：{0}", ex.Message));
        }
    }

    /// <summary>用户没经过本工具就直接开了游戏:如果云端有别的电脑推的新版本,提醒一下。</summary>
    async Task WarnIfRemoteAheadAsync()
    {
        try
        {
            using var store = CreateStore();
            var engine = CreateEngine(store);
            var ids = await engine.Repo.ListManifestIdsAsync(CancellationToken.None);
            if (ids.Count == 0) return;
            var head = await engine.Repo.GetManifestAsync(ids[^1], CancellationToken.None);
            if (engine.LoadState().BaseManifestId == head.Id || head.DeviceId == _cfg.DeviceId) return;
            var msg = F("「{0}」在{1}同步过新版本，本机正在玩的可能是旧存档。建议退出游戏、同步后再玩；在设置里配置 Steam 启动项可以自动先同步。", head.DeviceName, Friendly(head.CreatedUtc));
            Log("⚠ " + msg);
            Notify(L("云端有更新的存档"), msg, AlertKind.Warning);
        }
        catch (Exception ex)
        {
            Log(F("检查云端版本失败：{0}", ex.Message));
        }
    }

    /// <summary>Steam 启动项:先同步 → 启动游戏 → 等游戏退出 → 拍快照并同步 → 退出本程序。</summary>
    async Task SteamLaunchFlowAsync(string[] cmd)
    {
        _steamLaunchActive = true;
        Log(F("由 Steam 启动项接管：{0}", string.Join(' ', cmd)));
        var ok = await SyncAsync(SyncMode.Auto);
        if (!ok && !await ConfirmAsync(L("仍然启动游戏？"), L("同步没有成功完成，现在启动的话本机可能不是最新的存档。"), L("仍然启动"), AlertKind.Warning))
        {
            _reallyExit = true;
            Close();
            return;
        }
        Process? proc;
        try
        {
            var psi = new ProcessStartInfo(cmd[0]) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(cmd[0]) ?? "" };
            foreach (var a in cmd[1..]) psi.ArgumentList.Add(a);
            proc = Process.Start(psi);
        }
        catch (Exception ex)
        {
            await NotifyAsync(L("无法启动游戏"), ex.Message, AlertKind.Error);
            _reallyExit = true;
            Close();
            return;
        }
        Log(L("游戏已启动，退出后会自动同步"));
        WindowState = WindowState.Minimized;
        if (proc != null) await proc.WaitForExitAsync();
        // 启动链可能先起一个中间进程,以真正的游戏进程退出为准
        await Task.Delay(3000);
        // 游戏内重启(如装完 mod 后)会有几秒没有游戏进程:多等一会儿再确认一次
        do
        {
            while (GameInfo.IsRunning()) await Task.Delay(3000);
            await Task.Delay(TimeSpan.FromSeconds(ExitConfirmTicks * 5));
        } while (GameInfo.IsRunning());
        ShowFromTray();
        Log(L("游戏已退出，开始同步"));
        if (_cfg.SnapshotsEnabled) await TakeSnapshotAsync(L("退出游戏"), TimeSpan.Zero);
        if (await SyncAsync(SyncMode.Auto, confirmDestructive: false))
        {
            await Task.Delay(2000);
            _reallyExit = true;
            Close();
        }
        // 失败则留着窗口,自动重试
    }

    void ShowPending(SyncPlan p)
    {
        var up = p.Uploads.Count + p.RemoteDeletes.Count;
        var down = p.Downloads.Count + p.LocalDeletes.Count;
        StripPending.Text = p.IsEmpty ? L("待处理：0") : F("待处理：↑{0} ↓{1}", up, down) + (p.Conflicts.Count > 0 ? F(" 冲突 {0}", p.Conflicts.Count) : "");
    }

    // ───────────── 概览页 ─────────────

    async void BtnSync_Click(object sender, RoutedEventArgs e) => await SyncAsync(SyncMode.Auto);
    async void BtnUpload_Click(object sender, RoutedEventArgs e) => await SyncAsync(SyncMode.UploadOnly);
    async void BtnDownload_Click(object sender, RoutedEventArgs e) => await SyncAsync(SyncMode.DownloadOnly);
    void BtnCancel_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    async void BtnPreview_Click(object sender, RoutedEventArgs e)
    {
        var empty = true;
        foreach (var job in Jobs)
        {
            await RunAsync(Titled(L("检查差异"), job), async (engine, ct) =>
            {
                var preview = await engine.PreviewAsync(SyncMode.Auto, ct);
                Log(Describe(preview));
                ShowPending(preview.Plan);
                LogPlanDetails(preview.Plan, 200);
                empty &= preview.Plan.IsEmpty;
            }, job);
        }
        Toast(empty ? L("本机与云端一致") : L("差异已列在「活动」里"), AlertKind.Info);
    }

    async void BtnLaunch_Click(object sender, RoutedEventArgs e)
    {
        if (GameInfo.IsRunning())
        {
            Toast(L("游戏已经在运行了"), AlertKind.Info);
            return;
        }
        var ok = await SyncAsync(SyncMode.Auto);
        if (!ok && !await ConfirmAsync(L("仍然启动游戏？"), L("同步没有成功完成，现在启动的话本机可能不是最新的存档。"), L("仍然启动"), AlertKind.Warning))
            return;
        try
        {
            Process.Start(new ProcessStartInfo($"steam://rungameid/{GameInfo.SteamAppId}") { UseShellExecute = true });
            _syncAfterExit = true;
            Log(L("已通过 Steam 启动天际线2，退出游戏后会自动同步。"));
            Toast(L("正在通过 Steam 启动天际线2"));
        }
        catch (Exception ex)
        {
            Log(F("启动失败：{0}", ex.Message));
            _ = NotifyAsync(L("无法启动游戏"), ex.Message, AlertKind.Error);
        }
    }

    void ChkAutoOnExit_Click(object sender, RoutedEventArgs e)
    {
        _cfg.AutoSyncOnGameExit = ChkAutoOnExit.IsChecked == true;
        _cfgStore.Save(_cfg);
        _ = PushProfileAsync(quiet: true);
        UpdateAutoStrip();
    }

    void UpdateAutoStrip()
    {
        StripAuto.Text = F("自动同步：{0}", (_cfg.AutoSyncOnGameExit ? L("开启") : L("关闭")));
        DotAuto.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, _cfg.AutoSyncOnGameExit ? "Green" : "Gray");
    }

    void UpdateGameStatus(bool running)
    {
        StripGame.Text = running ? L("游戏：运行中") : L("游戏：未运行");
        DotGame.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, running ? "Orange" : "Gray");
        if (_busy) return;
        if (running) SetState(L("游戏运行中"), "Orange", SymbolRegular.Games24);
        else if (_lastStatusOk && StatState.Text == L("游戏运行中")) SetState(L("已就绪"), "Green", SymbolRegular.CheckmarkCircle24);
    }

    void SetState(string text, string brush, SymbolRegular icon)
    {
        if (_tray != null)
        {
            var tip = L("天际存档箱 · ") + text;
            _tray.Text = tip.Length > 63 ? tip[..63] : tip;
        }
        StatState.Text = text;
        StateIcon.Symbol = icon;
        _stateBrushKey = brush;
        StateIcon.SetResourceReference(ForegroundProperty, brush);
        StateHalo.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, brush);
    }

    async void GameTimer_Tick(object? sender, EventArgs e)
    {
        var game = GameInfo.Find();
        var running = game != null;
        // 刚看不到游戏进程时先别当退出:游戏内重启、启动器交接会有几秒空窗
        if (!running && _gameWasRunning && ++_gameMissTicks < ExitConfirmTicks) return;
        _gameMissTicks = 0;
        UpdateGameStatus(running);
        if (game != null && (_playKey == null || ++_playTicks >= 12)) TrackPlay(game);
        if (running && !_gameWasRunning)
        {
            Log(L("检测到天际线2 已启动"));
            _lastSnapshotUtc = DateTime.UtcNow;
            if (!_syncAfterExit && !_steamLaunchActive) _ = WarnIfRemoteAheadAsync();
        }
        if (running && _cfg.SnapshotsEnabled &&
            DateTime.UtcNow - _lastSnapshotUtc >= TimeSpan.FromMinutes(Math.Max(1, _cfg.SnapshotIntervalMinutes)))
        {
            _lastSnapshotUtc = DateTime.UtcNow;
            _ = TakeSnapshotAsync(L("游戏中定时"), TimeSpan.FromSeconds(15));
        }
        // 空闲时每 5 分钟看一眼云端,别的电脑推了新版本就提醒
        if (!running && !_busy && ++_idleTicks >= 60)
        {
            _idleTicks = 0;
            _ = RefreshStatusAsync();
        }
        var exited = _gameWasRunning && !running;
        _gameWasRunning = running;
        if (exited) EndPlay();
        if (!exited || _steamLaunchActive) return;

        Log(L("检测到天际线2 已退出"));
        if (_cfg.SnapshotsEnabled) await TakeSnapshotAsync(L("退出游戏"), TimeSpan.Zero);
        if (!(_cfg.AutoSyncOnGameExit || _syncAfterExit)) return;
        _syncAfterExit = false;
        // 给游戏/Steam 一点时间收尾
        await Task.Delay(TimeSpan.FromSeconds(8));
        if (GameInfo.IsRunning()) return;
        await SyncAsync(SyncMode.Auto, confirmDestructive: false);
    }

    // ───────────── 游玩时长 ─────────────

    /// <summary>记下(或续上)当前这一局;每分钟调用一次刷新"最后看到的时间"。游戏内重启换了进程号时仍算同一局。</summary>
    void TrackPlay(GameInfo.RunningGame game)
    {
        _playTicks = 0;
        if (_playKey == null)
        {
            _playStartUtc = game.StartUtc ?? DateTime.UtcNow;
            _playKey = PlayLog.KeyFor(game.Pid, game.StartUtc);
        }
        var key = _playKey;
        TryPlayLog(() => _playLog.Seen(key, _playStartUtc, DateTime.UtcNow));
        UpdatePlayCard();
    }

    void EndPlay()
    {
        if (_playKey is not { } key) return;
        _playKey = null;
        // 退出要连续几次检测才确认,结束时间往回算到第一次看不到游戏的时候
        var end = DateTime.UtcNow - TimeSpan.FromSeconds((ExitConfirmTicks - 1) * 5);
        TryPlayLog(() => _playLog.Ended(key, end));
        UpdatePlayCard();
    }

    void TryPlayLog(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log(F("记录游玩时长失败：{0}", ex.Message));
        }
    }

    static string Hours(TimeSpan t) =>
        t < TimeSpan.FromHours(1) ? F("{0} 分钟", (int)t.TotalMinutes) : F("{0:0.#} 小时", t.TotalHours);

    void UpdatePlayCard()
    {
        var sum = PlayLog.Summarize(_playLog.Load(), DateTime.Now);
        if (sum.Count == 0)
        {
            StatPlay.Text = "—";
            StatPlaySub.Text = L("玩一局后开始统计");
            return;
        }
        StatPlay.Text = F("近 7 天 {0}", Hours(sum.Last7Days));
        StatPlaySub.Text = F("今天 {0} · 累计 {1} · {2} 局", Hours(sum.Today), Hours(sum.Total), sum.Count);
        StatPlayCard.ToolTip = sum.Last is { } last
            ? F("最近一局：{0}，{1}", last.StartUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"), Hours(last.Duration))
            : null;
    }

    async Task RefreshStatusAsync()
    {
        UpdateAutoStrip();
        UpdatePlayCard();
        try
        {
            using var store = CreateStore();
            var engine = CreateEngine(store);
            StripTarget.Text = _cfg.Backend switch
            {
                BackendKind.Cloud => F("云端账号 · {0}", _cfg.Account.Username),
                BackendKind.S3 => $"S3 · {_cfg.S3.Bucket}/{_cfg.RemoteRoot}",
                BackendKind.WebDav => $"WebDAV · {_cfg.WebDav.Url}",
                _ => F("同步盘 · {0}", _cfg.SyncFolder.Path),
            };
            StripTarget.ToolTip = store.DisplayName;
            DotTarget.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "Blue");

            var ids = await engine.Repo.ListManifestIdsAsync(CancellationToken.None);
            var head = ids.Count > 0 ? await engine.Repo.GetManifestAsync(ids[^1], CancellationToken.None) : null;
            StatVersions.Text = F("{0} 个", ids.Count);
            StatVersionsSub.Text = head == null ? L("首次同步会上传本机内容") : F("最新含 {0} 个文件 · {1}", head.Files.Count, Fmt.Size(head.TotalSize));
            StatRemote.Text = head == null ? "—" : Friendly(head.CreatedUtc);
            StatRemoteSub.Text = head == null ? L("云端还没有版本") : F("来自「{0}」", head.DeviceName);

            var st = engine.LoadState();
            StatLastSync.Text = st.LastSyncUtc is { } last ? Friendly(last) : L("从未");
            StatLastSyncSub.Text = st.LastSyncUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? L("本机还没同步过");
            _lastStatusOk = true;
            if (GameInfo.IsRunning()) SetState(L("游戏运行中"), "Orange", SymbolRegular.Games24);
            else if (head != null && st.BaseManifestId != head.Id)
            {
                SetState(L("云端有新版本"), "Blue", SymbolRegular.CloudArrowDown24);
                if (st.BaseManifestId != null && head.DeviceId != _cfg.DeviceId && _notifiedHead != head.Id && !IsVisible)
                    Notify(L("云端有新版本"), F("「{0}」在{1}同步了新版本，打开程序同步一下吧。", head.DeviceName, Friendly(head.CreatedUtc)));
                _notifiedHead = head.Id;
            }
            else SetState(L("已就绪"), "Green", SymbolRegular.CheckmarkCircle24);
        }
        catch (Exception ex)
        {
            _lastStatusOk = false;
            SetState(L("还没准备好"), "Red", SymbolRegular.ErrorCircle24);
            StripTarget.Text = ex.Message + L("（到「设置」里配置同步位置）");
            StripTarget.ToolTip = ex.Message;
            DotTarget.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "Red");
            StatVersions.Text = StatRemote.Text = StatLastSync.Text = "—";
            StatVersionsSub.Text = StatRemoteSub.Text = StatLastSyncSub.Text = "";
        }
    }

    /// <summary>今天 21:30 / 昨天 09:12 / 09-26 18:00 / 2025-12-31</summary>
    static string Friendly(DateTime utc)
    {
        var t = utc.ToLocalTime();
        var days = (DateTime.Today - t.Date).Days;
        return days switch
        {
            0 => F("今天 {0:HH:mm}", t),
            1 => F("昨天 {0:HH:mm}", t),
            _ when t.Year == DateTime.Today.Year => t.ToString("MM-dd HH:mm"),
            _ => t.ToString("yyyy-MM-dd"),
        };
    }

    // ───────────── 历史页 ─────────────

    async void BtnHistoryRefresh_Click(object sender, RoutedEventArgs e) => await LoadHistoryAsync();

    /// <summary>历史版本页当前查看的任务(存档与 Mod 分开存储时可切换)。</summary>
    SyncJob HistoryJob => Jobs.Count > 1 && RbHistMods.IsChecked == true ? Jobs[1] : Jobs[0];

    void UpdateHistorySwitch() =>
        HistoryJobSwitch.Visibility = Jobs.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

    async void HistoryJob_Checked(object sender, RoutedEventArgs e)
    {
        if (!_initDone || HistoryList == null) return;
        HistoryList.ItemsSource = null;
        await LoadHistoryAsync();
    }

    Task<bool> LoadHistoryAsync() =>
        RunAsync(Titled(L("读取历史版本"), HistoryJob), async (engine, ct) =>
        {
            var ids = await engine.Repo.ListManifestIdsAsync(ct);
            var current = engine.LoadState().BaseManifestId;
            var rows = new List<HistoryRow>();
            var shown = ids.AsEnumerable().Reverse().Take(Math.Max(_cfg.KeepVersions, 30)).ToList();
            var i = 0;
            foreach (var id in shown)
            {
                var m = await engine.Repo.GetManifestAsync(id, ct);
                var saves = m.Files.Count(f => f.Path.EndsWith(".cok", StringComparison.OrdinalIgnoreCase) &&
                                               f.Path.StartsWith("Saves/", StringComparison.OrdinalIgnoreCase));
                var (kind, brush, icon) = m.Kind switch
                {
                    "upload" => (L("以本机为准"), "Orange", SymbolRegular.ArrowUpload24),
                    "restore" => (L("恢复"), "Purple", SymbolRegular.ArrowUndo24),
                    _ => (L("同步"), "Blue", SymbolRegular.ArrowSync24),
                };
                rows.Add(new HistoryRow(id, m.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"), m.DeviceName, kind,
                    F("{0} 个存档 · {1} 个文件 · {2}", saves, m.Files.Count, Fmt.Size(m.TotalSize)),
                    brush, icon, id == current ? Visibility.Visible : Visibility.Collapsed));
                ProgressText.Text = F("读取版本 {0} / {1}", ++i, shown.Count);
            }
            HistoryList.ItemsSource = rows;
            HistoryEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ((TextBlock)HistoryEmpty.Children[1]).Text = rows.Count == 0 ? L("云端还没有任何版本，先去「概览」同步一次") : "";
            HistoryFooter.Text = ids.Count > shown.Count
                ? F("显示最新 {0} 个 / 共 {1} 个版本", shown.Count, ids.Count)
                : F("共 {0} 个版本", ids.Count);
        }, HistoryJob);

    async void BtnRestoreRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } ||
            (HistoryList.ItemsSource as IEnumerable<HistoryRow>)?.FirstOrDefault(r => r.Id == id) is not { } row)
            return;
        var ok = await RunAsync(Titled(L("恢复历史版本"), HistoryJob), async (engine, ct) =>
        {
            var preview = await engine.PreviewRestoreAsync(row.Id, ct);
            Log(Describe(preview));
            LogPlanDetails(preview.Plan);
            if (!await ConfirmAsync(F("恢复到 {0} 的版本？", row.Time),
                    F("来自「{0}」。将下载 {1} 个文件、删除本机 {2} 个文件（仅限当前启用的同步内容）。\n被替换的文件会先备份，恢复结果会作为新版本推到云端。", row.Device, preview.Plan.Downloads.Count, preview.Plan.LocalDeletes.Count),
                    L("恢复"), AlertKind.Warning))
                return;
            var result = await engine.ExecuteAsync(preview, null, ct);
            Log("✓ " + Describe(result));
            Toast(F("已恢复到 {0} 的版本", row.Time));
        }, HistoryJob);
        await RefreshStatusAsync();
        if (ok) await LoadHistoryAsync();
    }

    async void BtnGc_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmAsync(L("清理旧版本？"), F("只保留最新 {0} 个版本，并删除云端不再被引用的文件。此操作不可撤销。", _cfg.KeepVersions), L("清理"),
                AlertKind.Warning))
            return;
        var ok = await RunAsync(Titled(L("清理旧版本"), HistoryJob), async (engine, ct) =>
        {
            var r = await engine.Repo.GcAsync(_cfg.KeepVersions, msg => Dispatcher.BeginInvoke(() => ProgressText.Text = msg), ct);
            Log(F("✓ 删除了 {0} 个旧版本、{1} 个不再引用的文件", r.ManifestsDeleted, r.BlobsDeleted));
            if (r.BlobsKeptRecent > 0) Log(F("{0} 个未引用的文件是 24 小时内上传的（可能属于其他电脑正在进行的同步），这次先保留", r.BlobsKeptRecent));
            Toast(F("已清理 {0} 个旧版本", r.ManifestsDeleted));
        }, HistoryJob);
        if (ok) await LoadHistoryAsync();
    }

    void BtnOpenBackups_Click(object sender, RoutedEventArgs e) => OpenFolder(AppPaths.Root);

    async void BtnVerify_Click(object sender, RoutedEventArgs e) =>
        await RunAsync(Titled(L("完整性检查"), HistoryJob), async (engine, ct) =>
        {
            var r = await engine.Repo.VerifyAsync(msg => Dispatcher.BeginInvoke(() => ProgressText.Text = msg), ct);
            Log(F("完整性检查：{0} 个版本、{1} 个文件；缺失 {2}，大小不符 {3}", r.Versions, r.Blobs, r.Missing, r.SizeMismatch));
            if (r.Missing == 0 && r.SizeMismatch == 0)
            {
                Toast(F("完整性正常 · {0} 个版本 · {1} 个文件", r.Versions, r.Blobs));
                return;
            }
            foreach (var id in r.AffectedVersions) Log(F("  受影响的版本：{0}", id));
            await NotifyAsync(L("有文件不完整"),
                F("{0} 个版本里有 {1} 个引用了缺失或大小不符的文件（缺失 {2}，大小不符 {3}）。\n", r.Versions, r.AffectedVersions.Count, r.Missing, r.SizeMismatch) +
                L("同步盘模式下通常是网盘客户端还没传完，稍后再检查；如果一直缺失，这些版本将无法恢复。"), AlertKind.Warning);
        }, HistoryJob);

    // ───────────── 本地备份页 ─────────────

    List<BackupEntry> _backups = [];

    void LoadBackups()
    {
        try
        {
            _backups = LocalBackups.List(AppPaths.Root);
        }
        catch (IOException ex)
        {
            Log(F("读取本地备份失败：{0}", ex.Message));
            _backups = [];
        }
        BackupList.ItemsSource = _backups.Select(b =>
        {
            var names = b.Files.Select(Path.GetFileName).Where(n => n != null && !n.EndsWith(".cid", StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
            var summary = names.Count == 0 ? F("{0} 个文件", b.Files.Count) : string.Join(L("、"), names) + (b.Files.Count > names.Count ? F(" 等 {0} 个文件", b.Files.Count) : "");
            var (kind, brush, icon) = b.Kind == BackupKind.InGame
                ? (L("游戏中快照"), "Orange", SymbolRegular.Camera24)
                : (L("同步前备份"), "Blue", SymbolRegular.ArrowSync24);
            return new BackupRow(b.Dir, b.Time.ToString("yyyy-MM-dd HH:mm:ss"), b.Note is { Length: > 0 } note ? $"{kind} · {note}" : kind,
                $"{summary} · {Fmt.Size(b.Size)}", brush, icon);
        }).ToList();
        BackupEmpty.Visibility = _backups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BackupFooter.Text = F("共 {0} 份 · 占用 {1} / 上限 {2} GB · 每类最多保留 {3} 份", _backups.Count, Fmt.Size(_backups.Sum(b => b.Size)), _cfg.LocalBackupMaxGB, _cfg.LocalBackupKeep);
    }

    BackupEntry? FindBackup(object sender) =>
        sender is Button { Tag: string dir } ? _backups.FirstOrDefault(b => b.Dir == dir) : null;

    void BtnBackupsRefresh_Click(object sender, RoutedEventArgs e) => LoadBackups();

    void BtnBackupOpen_Click(object sender, RoutedEventArgs e)
    {
        if (FindBackup(sender) is { } b) OpenFolder(b.Dir);
    }

    async void BtnBackupDelete_Click(object sender, RoutedEventArgs e)
    {
        if (FindBackup(sender) is not { } b) return;
        if (!await ConfirmAsync(L("删除这份备份？"), F("{0:yyyy-MM-dd HH:mm:ss} · {1} 个文件 · {2}。删除后无法找回。", b.Time, b.Files.Count, Fmt.Size(b.Size)), L("删除"), AlertKind.Warning))
            return;
        LocalBackups.Delete(b);
        LoadBackups();
        Toast(L("已删除"));
    }

    async void BtnBackupRestore_Click(object sender, RoutedEventArgs e)
    {
        if (FindBackup(sender) is not { } b || _busy) return;
        if (GameInfo.IsRunning())
        {
            await NotifyAsync(L("天际线2 正在运行"), L("请先退出游戏再恢复存档。"), AlertKind.Warning);
            return;
        }
        var list = string.Join("\n", b.Files.Take(6)) + (b.Files.Count > 6 ? F("\n…另有 {0} 个", b.Files.Count - 6) : "");
        if (!await ConfirmAsync(F("恢复 {0:yyyy-MM-dd HH:mm} 的备份？", b.Time),
                F("会把下列文件放回游戏目录，当前的版本会先另存一份备份：\n{0}\n\n下次同步时会把恢复的文件带到云端。", list), L("恢复"), AlertKind.Warning))
            return;
        try
        {
            var safety = new BackupSession(LocalBackups.BackupsDir(AppPaths.Root), _cfg.GameDataPath, DateTime.Now);
            var n = LocalBackups.Restore(b, _cfg.GameDataPath, safety);
            Log(F("已从本地备份恢复 {0} 个文件：{1}", n, b.Dir));
            Toast(F("已恢复 {0} 个文件", n));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log(F("恢复失败：{0}", ex.Message));
            await NotifyAsync(L("恢复失败"), ex.Message, AlertKind.Error);
        }
        LoadBackups();
    }

    async void BtnImport_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = L("选择要导入的天际线2 存档"), Filter = L("天际线2 存档 (*.cok)|*.cok"), Multiselect = true };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var done = SaveImporter.Import(_cfg.GameDataPath, dlg.FileNames, DateTime.Now);
            foreach (var d in done) Log(F("已导入存档：{0} → {1}", d.Source, d.Target));
            Toast(F("已导入 {0} 个存档，下次同步会带到云端", done.Count));
            if (GameInfo.IsRunning())
                await NotifyAsync(L("已导入"), L("游戏正在运行，可能要回到主菜单或重启游戏才能在读档列表里看到。"), AlertKind.Info);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            await NotifyAsync(L("导入失败"), ex.Message, AlertKind.Error);
        }
    }

    // ───────────── 自动更新 ─────────────

    async Task CheckUpdateAsync(bool silent)
    {
        if (string.IsNullOrWhiteSpace(_cfg.Account.ServerUrl))
        {
            if (!silent) Toast(L("未配置后台地址，无法自动检查更新"), AlertKind.Info);
            return;
        }
        try
        {
            var u = await Updater.CheckAsync(_cfg.Account.ServerUrl, CancellationToken.None);
            _cfg.LastUpdateCheckUtc = DateTime.UtcNow;
            _cfgStore.Save(_cfg);
            if (u == null)
            {
                if (!silent) Toast(F("已是最新版本 v{0}", Updater.Current.ToString(3)));
                return;
            }
            _pendingUpdate = u;
            UpdateHintText.Text = F("新版本 v{0}", u.Version.ToString(3));
            UpdateHint.Visibility = Visibility.Visible;
            Log(F("发现新版本 v{0}", u.Version.ToString(3)));
            if (silent) Notify(L("有新版本"), F("天际存档箱 v{0} 已发布，点左下角可以更新。", u.Version.ToString(3)));
            else await OfferUpdateAsync(u);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or InvalidDataException or TaskCanceledException
                                       or System.Text.Json.JsonException)
        {
            Log(F("检查更新失败：{0}", ex.Message));
            if (!silent) await NotifyAsync(L("检查更新失败"), ex.Message, AlertKind.Warning);
        }
    }

    async Task OfferUpdateAsync(UpdateInfo u)
    {
        var notes = string.IsNullOrWhiteSpace(u.Notes) ? "" : "\n\n" + (u.Notes.Length > 400 ? u.Notes[..400] + L("…") : u.Notes);
        if (await AlertAsync(F("发现新版本 v{0}", u.Version.ToString(3)), F("当前版本 v{0}。{1}", Updater.Current.ToString(3), notes),
                [L("以后再说"), L("立即更新")], primary: 1, cancel: 0, kind: AlertKind.Info) != 1)
            return;
        if (_busy)
        {
            Toast(L("正在同步，完成后再更新"), AlertKind.Info);
            return;
        }
        SetBusy(true, L("下载更新"));
        try
        {
            var progress = new Progress<double>(f =>
            {
                Bar.Value = f;
                ProgressPct.Text = $"{f:P0}";
                ProgressText.Text = L("下载更新");
            });
            var file = await Updater.DownloadAsync(_cfg.Account.ServerUrl, u, progress, CancellationToken.None);
            ProgressText.Text = L("正在启动新版本…");
            Log(L("正在启动新版本…"));
            // 让出界面与托盘给新版本;新版本启动失败时本进程会回滚并恢复
            if (_tray != null) _tray.Visible = false;
            Hide();
            var failure = await Updater.ApplyAndVerifyAsync(file);
            await Updater.ReportAsync(_cfg.Account.ServerUrl, Updater.Current, u.Version, failure == null, failure);
            if (failure == null)
            {
                _reallyExit = true;
                _closeConfirmed = true;
                SetBusy(false);
                Close();
                return;
            }
            if (_tray != null) _tray.Visible = true;
            SetBusy(false);
            ShowFromTray();
            Log(F("✗ v{0} 启动失败，已回滚：{1}", u.Version.ToString(3), failure));
            await NotifyAsync(L("新版本启动失败，已回滚"),
                F("v{0} 没能正常启动（{1}），已恢复到 v{2}，问题已报告给服务器。", u.Version.ToString(3), failure, Updater.Current.ToString(3)),
                AlertKind.Warning);
        }
        catch (Exception ex)
        {
            if (_tray != null) _tray.Visible = true;
            if (!IsVisible) ShowFromTray();
            SetBusy(false);
            Log(F("更新失败：{0}", ex.Message));
            await NotifyAsync(L("更新失败"), ex.Message, AlertKind.Error);
        }
    }

    async void UpdateHint_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate != null) await OfferUpdateAsync(_pendingUpdate);
    }

    async void BtnCheckUpdate_Click(object sender, RoutedEventArgs e) => await CheckUpdateAsync(silent: false);

    void BtnCopyLaunchOption_Click(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(LaunchOption.Text);
        Toast(L("已复制，粘贴到 Steam 的「启动选项」里"));
    }

    // ───────────── 设置页 ─────────────

    bool _loadingSettings;

    void LoadSettingsToUi()
    {
        _loadingSettings = true;
        try { LoadSettingsToUiCore(); }
        finally { _loadingSettings = false; }
    }

    void LoadSettingsToUiCore()
    {
        RbAcctLocal.IsChecked = _cfg.Account.Mode == "local";
        RbAcctCloud.IsChecked = _cfg.Account.Mode != "local";
        RbModNone.IsChecked = _cfg.ModStorage == "none";
        RbModFolder.IsChecked = _cfg.ModStorage == "SyncFolder";
        RbModWebDav.IsChecked = _cfg.ModStorage == "WebDav";
        RbModS3.IsChecked = _cfg.ModStorage == "S3";
        RbModSame.IsChecked = _cfg.ModStorage is not ("none" or "SyncFolder" or "WebDav" or "S3");
        RbCloud.IsChecked = _cfg.Backend == BackendKind.Cloud;
        RbS3.IsChecked = _cfg.Backend == BackendKind.S3;
        RbWebDav.IsChecked = _cfg.Backend == BackendKind.WebDav;
        RbFolder.IsChecked = _cfg.Backend == BackendKind.SyncFolder;
        WebDavUrl.Text = _cfg.WebDav.Url;
        WebDavUser.Text = _cfg.WebDav.Username;
        WebDavPassword.Password = _cfg.WebDav.Password;
        S3Endpoint.Text = _cfg.S3.Endpoint;
        S3Region.Text = _cfg.S3.Region;
        S3Bucket.Text = _cfg.S3.Bucket;
        S3AccessKey.Text = _cfg.S3.AccessKey;
        S3SecretKey.Password = _cfg.S3.SecretKey;
        S3PathStyle.IsChecked = _cfg.S3.ForcePathStyle;
        SyncFolderPath.Text = _cfg.SyncFolder.Path;
        RemoteRoot.Text = _cfg.RemoteRoot;
        GameDataPath.Text = _cfg.GameDataPath;
        DeviceName.Text = _cfg.DeviceName;
        Parallelism.Text = _cfg.Parallelism.ToString();
        KeepVersions.Text = _cfg.KeepVersions.ToString();
        foreach (var (id, box) in _scopeBoxes) box.IsChecked = _cfg.EnabledScopes.Contains(id);
        CustomIncludes.Text = string.Join(Environment.NewLine, _cfg.CustomIncludes);
        ChkAutoOnExit.IsChecked = _cfg.AutoSyncOnGameExit;
        ChkCloseToTray.IsChecked = _cfg.CloseToTray;
        ChkAutoStart.IsChecked = _cfg.AutoStart;
        ChkSnapshots.IsChecked = _cfg.SnapshotsEnabled;
        SnapshotInterval.Text = _cfg.SnapshotIntervalMinutes.ToString();
        BackupKeep.Text = _cfg.LocalBackupKeep.ToString();
        BackupMaxGB.Text = _cfg.LocalBackupMaxGB.ToString();
        ChkAutoUpdate.IsChecked = _cfg.AutoCheckUpdate;
        RbThemeDark.IsChecked = _cfg.Theme == "dark";
        RbThemeLight.IsChecked = _cfg.Theme == "light";
        RbThemeSystem.IsChecked = _cfg.Theme is not ("dark" or "light");
        UpdateAccountUi();
        UpdateHistorySwitch();
        RbLangEn.IsChecked = _cfg.Language == "en";
        RbLangZh.IsChecked = _cfg.Language != "en";
        UpdateBackendPanels();
    }

    BackendKind SelectedBackend =>
        RbCloud.IsChecked == true ? BackendKind.Cloud
        : RbS3.IsChecked == true ? BackendKind.S3
        : RbWebDav.IsChecked == true ? BackendKind.WebDav : BackendKind.SyncFolder;

    /// <summary>存储方式点选即生效(不必再点「保存」),并推送到云端配置。</summary>
    void Backend_Checked(object sender, RoutedEventArgs e)
    {
        UpdateBackendPanels();
        if (_loadingSettings || !_initDone || RbModNone == null || RbCloud == null) return;
        var (backend, mods) = (SelectedBackend, SelectedModStorage);
        if (backend == _cfg.Backend && mods == _cfg.ModStorage) return;
        _cfg.Backend = backend;
        _cfg.ModStorage = mods;
        _cfgStore.Save(_cfg);
        Log(F("存储方式已切换：存档 → {0}，Mod → {1}", BackendName(backend), _cfg.EffectiveModBackend() is { } m ? BackendName(m) : L("仅订阅清单")));
        UpdateHistorySwitch();
        HistoryList.ItemsSource = null;
        _ = RefreshStatusAsync();
        _ = PushProfileAsync(quiet: true);
    }

    static string BackendName(BackendKind k) => k switch
    {
        BackendKind.Cloud => L("云端账号"),
        BackendKind.WebDav => "WebDAV",
        BackendKind.S3 => "S3",
        _ => L("同步盘"),
    };

    string SelectedModStorage =>
        RbModNone.IsChecked == true ? "none"
        : RbModFolder.IsChecked == true ? "SyncFolder"
        : RbModWebDav.IsChecked == true ? "WebDav"
        : RbModS3.IsChecked == true ? "S3" : "same";

    /// <summary>界面上当前选择对应的 Mod 实际存储(与 AppConfig.EffectiveModBackend 同一规则)。</summary>
    BackendKind? SelectedModBackend => new AppConfig { Backend = SelectedBackend, ModStorage = SelectedModStorage }.EffectiveModBackend();

    bool CloudMode => RbAcctCloud?.IsChecked == true;

    void UpdateBackendPanels()
    {
        if (PanelFolder == null || PanelS3 == null || PanelWebDav == null || PanelCloud == null || RbS3 == null || RbWebDav == null || RbCloud == null
            || RbModNone == null || RbModSame == null || RbAcctCloud == null || ModStorageDesc == null)
            return; // InitializeComponent 期间
        // 「云端账号」存储只在云账号模式下可选
        RbCloud.Visibility = CloudMode ? Visibility.Visible : Visibility.Collapsed;
        if (!CloudMode && RbCloud.IsChecked == true) RbFolder.IsChecked = true;
        var k = SelectedBackend;
        var mods = SelectedModBackend;
        ModStorageDesc.Text = mods switch
        {
            null => L("不同步 mod 文件，只上报 Paradox Mods 订阅清单；新电脑由游戏按订阅自动下载"),
            _ when mods == k => L("与存档存在同一个位置"),
            _ => L("存档和 Mod 分开存储，各有独立的历史版本"),
        };
        PanelCloud.Visibility = k == BackendKind.Cloud ? Visibility.Visible : Visibility.Collapsed;
        if (k == BackendKind.Cloud) _ = RefreshCloudUsageAsync();
        bool Uses(BackendKind b) => k == b || mods == b;
        PanelWebDav.Visibility = Uses(BackendKind.WebDav) ? Visibility.Visible : Visibility.Collapsed;
        PanelFolder.Visibility = Uses(BackendKind.SyncFolder) ? Visibility.Visible : Visibility.Collapsed;
        PanelS3.Visibility = Uses(BackendKind.S3) ? Visibility.Visible : Visibility.Collapsed;
    }

    void Step_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        var parts = tag.Split(':');
        var (box, min, max) = parts[0] switch
        {
            "Parallelism" => (Parallelism, 1, 16),
            "SnapshotInterval" => (SnapshotInterval, 5, 120),
            "BackupKeep" => (BackupKeep, 1, 200),
            "BackupMaxGB" => (BackupMaxGB, 1, 500),
            _ => (KeepVersions, 1, 999),
        };
        var cur = int.TryParse(box.Text, out var v) ? v : min;
        box.Text = Math.Clamp(cur + int.Parse(parts[1]), min, max).ToString();
    }

    async Task<bool> ReadSettingsFromUiAsync()
    {
        if (!int.TryParse(Parallelism.Text, out var par) || par is < 1 or > 16)
        {
            await NotifyAsync(L("设置有误"), L("并发传输数应为 1~16。"), AlertKind.Warning);
            return false;
        }
        if (!int.TryParse(KeepVersions.Text, out var keep) || keep < 1)
        {
            await NotifyAsync(L("设置有误"), L("云端保留版本数至少为 1。"), AlertKind.Warning);
            return false;
        }
        if (!int.TryParse(SnapshotInterval.Text, out var snapMin) || snapMin is < 5 or > 120 ||
            !int.TryParse(BackupKeep.Text, out var bkKeep) || bkKeep is < 1 or > 200 ||
            !int.TryParse(BackupMaxGB.Text, out var bkGb) || bkGb is < 1 or > 500)
        {
            await NotifyAsync(L("设置有误"), L("快照间隔应为 5~120 分钟，备份份数 1~200，容量上限 1~500 GB。"), AlertKind.Warning);
            return false;
        }
        var scopes = _scopeBoxes.Where(kv => kv.Value.IsChecked == true).Select(kv => kv.Key).ToList();
        var custom = CustomIncludes.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (scopes.Count == 0 && custom.Count == 0)
        {
            await NotifyAsync(L("设置有误"), L("至少选择一项同步内容。"), AlertKind.Warning);
            return false;
        }

        var newRemote = (SelectedBackend, RemoteRoot.Text.Trim());
        if (newRemote != (_cfg.Backend, _cfg.RemoteRoot))
            Log(L("云端目标已变更：同步基线按目标分别保存，切换回来不影响原有进度。"));

        _cfg.Backend = SelectedBackend;
        _cfg.ModStorage = SelectedModStorage;
        _cfg.Account.Mode = CloudMode ? "cloud" : "local";
        _cfg.S3.Endpoint = S3Endpoint.Text.Trim();
        _cfg.S3.Region = S3Region.Text.Trim();
        _cfg.S3.Bucket = S3Bucket.Text.Trim();
        _cfg.S3.AccessKey = S3AccessKey.Text.Trim();
        _cfg.S3.SecretKey = S3SecretKey.Password.Trim();
        _cfg.S3.ForcePathStyle = S3PathStyle.IsChecked == true;
        _cfg.SyncFolder.Path = SyncFolderPath.Text.Trim();
        _cfg.WebDav.Url = WebDavUrl.Text.Trim();
        _cfg.WebDav.Username = WebDavUser.Text.Trim();
        _cfg.WebDav.Password = WebDavPassword.Password;
        _cfg.RemoteRoot = string.IsNullOrWhiteSpace(RemoteRoot.Text) ? "CS2CloudSync" : RemoteRoot.Text.Trim();
        _cfg.GameDataPath = GameDataPath.Text.Trim();
        _cfg.DeviceName = string.IsNullOrWhiteSpace(DeviceName.Text) ? Environment.MachineName : DeviceName.Text.Trim();
        _cfg.Parallelism = par;
        _cfg.KeepVersions = keep;
        _cfg.EnabledScopes = scopes;
        _cfg.CustomIncludes = custom;
        _cfg.CloseToTray = ChkCloseToTray.IsChecked == true;
        _cfg.AutoStart = ChkAutoStart.IsChecked == true;
        _cfg.SnapshotsEnabled = ChkSnapshots.IsChecked == true;
        _cfg.SnapshotIntervalMinutes = snapMin;
        _cfg.LocalBackupKeep = bkKeep;
        _cfg.LocalBackupMaxGB = bkGb;
        _cfg.AutoCheckUpdate = ChkAutoUpdate.IsChecked == true;
        return true;
    }

    async void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        if (!await ReadSettingsFromUiAsync()) return;
        _cfgStore.Save(_cfg);
        try
        {
            AutoStart.Apply(_cfg.AutoStart);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            Log(F("设置开机启动失败：{0}", ex.Message));
        }
        EnforceBackupLimits();
        UpdateHistorySwitch();
        Log(L("设置已保存"));
        if (!Directory.Exists(_cfg.GameDataPath))
        {
            Log(F("⚠ 游戏数据目录不存在：{0}", _cfg.GameDataPath));
            Toast(L("已保存，但游戏数据目录不存在"), AlertKind.Warning);
        }
        else Toast(L("设置已保存"));
        await RefreshStatusAsync();
        await PushProfileAsync(quiet: false);
    }

    async void BtnTest_Click(object sender, RoutedEventArgs e)
    {
        if (!await ReadSettingsFromUiAsync()) return;
        foreach (var job in Jobs)
        await RunAsync(Titled(L("测试连接"), job), async (engine, ct) =>
        {
            var store = engine.Repo.Store;
            var ids = await engine.Repo.ListManifestIdsAsync(ct);
            Log(F("读取成功，云端已有 {0} 个版本", ids.Count));
            var probe = Path.Combine(Path.GetTempPath(), $"cs2sync-probe-{Guid.NewGuid():N}.txt");
            try
            {
                await File.WriteAllTextAsync(probe, $"CS2CloudSync probe {DateTime.Now:O}", ct);
                var sha = await Hashing.Sha256FileAsync(probe, ct);
                var remotePath = $"_probe/{Path.GetFileName(probe)}";
                await store.UploadFileAsync(remotePath, probe, sha, ct);
                using var ms = new MemoryStream();
                await store.DownloadToAsync(remotePath, ms, ct);
                await store.DeleteAsync(remotePath, ct);
                var good = ms.Length == new FileInfo(probe).Length;
                Log(good ? L("✓ 写入 / 读取 / 删除 均正常") : L("⚠ 读回内容长度不一致"));
                if (good) Toast(F("连接正常 · 云端已有 {0} 个版本", ids.Count));
                else _ = NotifyAsync(L("连接异常"), L("写入后读回的内容长度不一致。"), AlertKind.Warning);
            }
            finally
            {
                File.Delete(probe);
            }
        }, job);
    }

    void BtnBrowseGame_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = L("选择天际线2 数据目录（Cities Skylines II）"), InitialDirectory = GameDataPath.Text };
        if (dlg.ShowDialog(this) == true) GameDataPath.Text = dlg.FolderName;
    }

    void BtnBrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = L("选择网盘客户端的同步盘文件夹") };
        if (dlg.ShowDialog(this) == true) SyncFolderPath.Text = dlg.FolderName;
    }

    void BtnOpenConfig_Click(object sender, RoutedEventArgs e) => OpenFolder(AppPaths.Root);

    static void OpenFolder(string dir)
    {
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }
}
