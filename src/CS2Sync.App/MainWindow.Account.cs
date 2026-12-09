using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using CS2Sync.Core.Account;
using CS2Sync.Core.Config;
using CS2Sync.Core.Sync;
using static CS2Sync.App.Loc;

namespace CS2Sync.App;

/// <summary>配置后台账号:登录 / 激活 / 找回,配置拉取与推送,设备状态上报。</summary>
public partial class MainWindow
{
    /// <summary>云账号模式且已登录:才会拉取/推送配置、上报设备、可用托管存储。</summary>
    bool CloudActive => _cfg.Account.Mode != "local" && _cfg.Account.LoggedIn;

    async void AccountMode_Checked(object sender, RoutedEventArgs e)
    {
        if (RbAcctCloud == null || RbAcctLocal == null || !IsInitialized) return;
        var mode = RbAcctLocal.IsChecked == true ? "local" : "cloud";
        UpdateBackendPanels();
        if (mode == _cfg.Account.Mode) return;
        _cfg.Account.Mode = mode;
        if (mode == "local" && _cfg.Backend == BackendKind.Cloud) _cfg.Backend = BackendKind.SyncFolder;
        _cfgStore.Save(_cfg);
        UpdateAccountUi();
        if (mode == "cloud" && _cfg.Account.LoggedIn && _initDone)
        {
            try { await PullProfileAsync(interactive: false); }
            catch (Exception ex) when (ex is AccountException or HttpRequestException or TaskCanceledException) { Log(F("拉取云端配置失败：{0}", ex.Message)); }
        }
    }

    AccountClient NewAccountClient() =>
        new(_cfg.Account.ServerUrl) { Token = _cfg.Account.Token.Length > 0 ? _cfg.Account.Token : null };

    byte[] DataKey => Convert.FromBase64String(_cfg.Account.DataKey);

    void UpdateAccountUi()
    {
        var a = _cfg.Account;
        var local = a.Mode == "local";
        AccountModeDesc.Text = local
            ? L("不登录，配置只保存在这台电脑上")
            : a.LoggedIn
                ? F("已登录 {0}，配置随账号走（版本 {1}）", a.Username, a.ProfileVersion)
                : L("点右上角头像登录；配置随账号走，还可以把存档放在云端账号里");
        NavNotes.Visibility = CloudActive || _headless ? Visibility.Visible : Visibility.Collapsed;
        if (!CloudActive && NavNotes.IsChecked == true && !_headless) NavHome.IsChecked = true;
        var initial = a.Username.Length > 0 ? a.Username[..1].ToUpperInvariant() : "";
        foreach (var (circle, icon, text) in new[] { (TopAvatar, TopAvatarIcon, TopAvatarText), (PopupAvatar, PopupAvatarIcon, PopupAvatarText) })
        {
            icon.Visibility = a.LoggedIn ? Visibility.Collapsed : Visibility.Visible;
            text.Visibility = a.LoggedIn ? Visibility.Visible : Visibility.Collapsed;
            text.Text = initial;
            circle.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, a.LoggedIn ? "Accent" : "Gray");
        }
        var server = Uri.TryCreate(a.ServerUrl, UriKind.Absolute, out var su) ? su.Host : a.ServerUrl;
        PopupTitle.Text = a.Username;
        PopupSub.Text = server + (a.ProfileVersion > 0 ? " · " + F("配置版本 {0}", a.ProfileVersion) : "");
        AvatarButton.ToolTip = a.LoggedIn ? F("已登录 {0} · {1}", a.Username, server) : L("登录账号");
        BtnCloudLogin.Visibility = a.LoggedIn ? Visibility.Collapsed : Visibility.Visible;
        if (!a.LoggedIn)
        {
            CloudStatus.Text = L("请先登录账号");
            CloudUsageText.Text = "";
            CloudUsageBar.Value = 0;
        }
    }

    /// <summary>刷新「云端账号」存储的空间用量。</summary>
    async Task RefreshCloudUsageAsync()
    {
        if (!_cfg.Account.LoggedIn || _headless) return;
        try
        {
            using var client = NewAccountClient();
            var u = await client.StorageUsageAsync(CancellationToken.None);
            if (!u.Enabled)
            {
                CloudStatus.Text = L("服务器还没有开启云端存储");
                CloudUsageText.Text = "";
                CloudUsageBar.Value = 0;
                return;
            }
            CloudStatus.Text = F("已登录 {0}", _cfg.Account.Username);
            CloudUsageText.Text = F("已用 {0} / {1}", Fmt.Size(u.Used), Fmt.Size(u.Quota));
            CloudUsageBar.Value = u.Quota > 0 ? Math.Clamp((double)u.Used / u.Quota, 0, 1) : 0;
        }
        catch (AccountException e) when (e.Unauthorized)
        {
            HandleUnauthorized();
        }
        catch (Exception e) when (e is AccountException or HttpRequestException or TaskCanceledException)
        {
            CloudStatus.Text = F("读取空间用量失败：{0}", e.Message);
        }
    }

    // ───────── 右上角头像菜单 ─────────

    async void AvatarButton_Click(object sender, RoutedEventArgs e)
    {
        if (_cfg.Account.LoggedIn) AccountPopup.IsOpen = !AccountPopup.IsOpen;
        else await ShowLoginDialogAsync();
    }

    async void MenuLogin_Click(object sender, RoutedEventArgs e) => await ShowLoginDialogAsync();

    async void MenuPull_Click(object sender, RoutedEventArgs e)
    {
        AccountPopup.IsOpen = false;
        await AccountActionAsync(() => PullProfileAsync(interactive: true));
    }

    void OpenWeb(string hash = "")
    {
        AccountPopup.IsOpen = false;
        var url = ServerUrlInput();
        if (url.Length == 0)
        {
            Toast(L("请先填写后台地址"), AlertKind.Warning);
            return;
        }
        Process.Start(new ProcessStartInfo(url.TrimEnd('/') + "/" + hash) { UseShellExecute = true });
    }

    void MenuWeb_Click(object sender, RoutedEventArgs e) => OpenWeb();

    void MenuPassword_Click(object sender, RoutedEventArgs e) => OpenWeb("#security");

    async void MenuLogout_Click(object sender, RoutedEventArgs e)
    {
        AccountPopup.IsOpen = false;
        if (!await ConfirmAsync(L("退出登录？"), L("本机已应用的配置和凭据会保留；之后修改设置不再同步到云端。"), L("退出登录")))
            return;
        await AccountActionAsync(async () =>
        {
            using var client = NewAccountClient();
            await client.LogoutAsync(CancellationToken.None);
        });
        _cfg.Account.Token = "";
        _cfg.Account.DataKey = "";
        _cfg.Account.ProfileVersion = 0;
        if (_cfg.Backend == BackendKind.Cloud) _cfg.Backend = BackendKind.SyncFolder;
        _cfgStore.Save(_cfg);
        LoadSettingsToUi();
        Toast(L("已退出登录"));
    }

    /// <summary>登录框:只有登录;激活、找回密码、修改密码都在网页后台完成。</summary>
    async Task ShowLoginDialogAsync()
    {
        AccountPopup.IsOpen = false;
        // 后台开了统一认证(OIDC)就给一个免密码登录的按钮;探测不到(未配置/旧后台/离线)就只显示密码登录
        // 截图模式(CI)不联网探测:直接显示按钮,也免得对话框晚于截图流程的 CloseDialog 才弹出而卡住
        var oidc = _headless;
        var initialUrl = ServerUrlInput();
        if (!_headless && initialUrl.Length > 0)
        {
            try
            {
                using var probe = new AccountClient(initialUrl);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                oidc = await probe.OidcEnabledAsync(cts.Token);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or ArgumentException) { }
        }
        var (panel, value) = Fields((L("后台地址"), false), (L("用户名"), false), (L("密码"), true));
        var urlBox = (TextBox)panel.Children[1];
        urlBox.Text = initialUrl;
        ((TextBox)panel.Children[3]).Text = _cfg.Account.Username;
        var links = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 0) };
        foreach (var (text, hash) in new[] { (L("没有账号？去网页激活"), "#activate"), (L("忘记密码"), "#recover") })
        {
            var link = new Button { Content = text, Style = (Style)FindResource("LinkButton") };
            link.Click += (_, _) =>
            {
                var typedUrl = NormalizeServerUrl(value(0));
                if (typedUrl.Length > 0) _cfg.Account.ServerUrl = typedUrl;
                CloseDialog(-1);
                OpenWeb(hash);
            };
            links.Children.Add(link);
        }
        panel.Children.Add(links);
        var sso = new Button
        {
            Content = L("用统一认证登录"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 12, 0, 0),
            Padding = new Thickness(0, 8, 0, 8),
            Visibility = oidc ? Visibility.Visible : Visibility.Collapsed,
        };
        sso.Click += (_, _) =>
        {
            var typedUrl = NormalizeServerUrl(value(0));
            if (typedUrl.Length > 0) _cfg.Account.ServerUrl = typedUrl;
            CloseDialog(-1);
            _ = OidcLoginAsync();
        };
        panel.Children.Add(sso);
        if (!_headless)
        {
            CancellationTokenSource? probeCts = null;
            string lastProbed = initialUrl;
            urlBox.LostFocus += async (_, _) =>
            {
                var candidate = NormalizeServerUrl(urlBox.Text);
                if (candidate.Length == 0 || candidate == lastProbed) return;
                lastProbed = candidate;
                probeCts?.Cancel();
                probeCts?.Dispose();
                probeCts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                var ct = probeCts.Token;
                var enabled = false;
                try
                {
                    using var p = new AccountClient(candidate);
                    enabled = await p.OidcEnabledAsync(ct);
                }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException or ArgumentException) { }
                if (!ct.IsCancellationRequested)
                    sso.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            };
        }
        Dispatcher.BeginInvoke(() => (initialUrl.Length == 0 ? panel.Children[1] : _cfg.Account.Username.Length == 0 ? panel.Children[3] : panel.Children[5]).Focus(),
            System.Windows.Threading.DispatcherPriority.Input);
        if (await AlertAsync(L("登录云账号"), L("登录后配置随账号走，换电脑登录即可直接使用。"), [L("取消"), L("登录")], primary: 1, cancel: 0,
                kind: AlertKind.Info, extra: panel, width: 380) != 1)
            return;
        var url = NormalizeServerUrl(value(0));
        var user = value(1);
        var password = value(2);
        if (url.Length == 0 || user.Length == 0 || password.Length == 0)
        {
            Toast(L("请填写后台地址、用户名和密码"), AlertKind.Warning);
            return;
        }
        await AccountActionAsync(async () =>
        {
            using var client = new AccountClient(url);
            var session = await client.LoginAsync(user, password, _cfg.DeviceName, CancellationToken.None);
            // 后台开了统一认证时,把数据密钥交给后台托管,之后换电脑可以只用统一认证登录
            await client.EnsureEscrowAsync(session.DataKey, CancellationToken.None);
            OnLoggedIn(session, url);
            await PullProfileAsync(interactive: true);
            _ = ReportDeviceAsync();
        });
    }

    /// <summary>统一认证登录:浏览器里完成认证,本机端口收回调,后台下发托管的数据密钥。</summary>
    async Task OidcLoginAsync()
    {
        var url = ServerUrlInput();
        if (url.Length == 0)
        {
            Toast(L("请先填写后台地址"), AlertKind.Warning);
            return;
        }
        await AccountActionAsync(async () =>
        {
            using var client = new AccountClient(url);
            Toast(L("已在浏览器打开统一认证，完成后回到这里"), AlertKind.Info);
            var session = await client.LoginWithOidcAsync(_cfg.DeviceName,
                u => Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }), CancellationToken.None);
            OnLoggedIn(session, url);
            await PullProfileAsync(interactive: true);
            _ = ReportDeviceAsync();
        });
    }

    void OnLoggedIn(AccountSession s, string serverUrl)
    {
        _cfg.Account.ServerUrl = serverUrl;
        _cfg.Account.Username = s.Username;
        _cfg.Account.Token = s.Token;
        _cfg.Account.DataKey = Convert.ToBase64String(s.DataKey);
        _cfg.Account.ProfileVersion = 0;
        _cfg.Account.LastCloudSettings = "";
        _cfg.Account.Mode = "cloud";
        _cfgStore.Save(_cfg);
        Log(F("已登录配置后台：{0}", s.Username));
        LoadSettingsToUi();
    }

    /// <summary>令牌失效(被登出、改了密码、管理员重置):清掉本地登录态,保留已应用的配置。</summary>
    void HandleUnauthorized()
    {
        _cfg.Account.Token = "";
        _cfg.Account.DataKey = "";
        _cfgStore.Save(_cfg);
        UpdateAccountUi();
        Notify(L("需要重新登录"), L("配置后台的登录已失效（可能在其他设备改了密码），请到设置里重新登录。"), AlertKind.Warning);
    }

    /// <summary>规范化后台地址:未写协议时自动补全 https://。</summary>
    static string NormalizeServerUrl(string? raw)
    {
        var s = (raw ?? "").Trim().TrimEnd('/');
        if (s.Length == 0) return "";
        return s.Contains("://", StringComparison.Ordinal) ? s : "https://" + s;
    }

    /// <summary>配置后台地址(由用户在登录框填写或保存在 config.json)。</summary>
    string ServerUrlInput() => NormalizeServerUrl(_cfg.Account.ServerUrl);

    /// <summary>账号操作统一的执行与报错。</summary>
    async Task AccountActionAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (AccountException e) when (e.Unauthorized)
        {
            HandleUnauthorized();
        }
        catch (AccountException e)
        {
            await NotifyAsync(L("配置后台"), e.Message, AlertKind.Warning);
        }
        catch (CryptographicException)
        {
            await NotifyAsync(L("无法解密"), L("密钥不匹配：密码或恢复码不对，或账号已被管理员重置。"), AlertKind.Error);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or ArgumentException)
        {
            await NotifyAsync(L("连不上配置后台"), e.Message, AlertKind.Error);
        }
    }

    /// <summary>对话框里的一组输入框(标签 + 输入控件)。</summary>
    static (StackPanel Panel, Func<int, string> Value) Fields(params (string Label, bool Secret)[] fields)
    {
        var panel = new StackPanel();
        var inputs = new List<Control>();
        foreach (var (label, secret) in fields)
        {
            panel.Children.Add(new TextBlock { Text = label, FontSize = 12, Margin = new Thickness(2, 6, 0, 3) });
            Control input = secret ? new PasswordBox() : new TextBox();
            inputs.Add(input);
            panel.Children.Add(input);
        }
        return (panel, i => inputs[i] is PasswordBox p ? p.Password : ((TextBox)inputs[i]).Text.Trim());
    }

    /// <summary>
    /// 配置的拉取与推送串行执行:改设置时会连着触发好几次推送,并发发出去都带同一个基线版本,
    /// 后到的会撞乐观锁,把本机自己刚传的版本误报成「被其他设备修改」。
    /// </summary>
    readonly SemaphoreSlim _profileGate = new(1, 1);

    /// <summary>拉取云端配置;云端比本机新就应用。云端还是空的且是交互操作时,把本机配置作为初始版本上传。</summary>
    async Task PullProfileAsync(bool interactive)
    {
        if (!CloudActive) return;
        await _profileGate.WaitAsync();
        try
        {
            await PullProfileCoreAsync(interactive);
        }
        finally
        {
            _profileGate.Release();
        }
    }

    async Task PullProfileCoreAsync(bool interactive)
    {
        if (!CloudActive) return;
        using var client = NewAccountClient();
        var p = await client.GetProfileAsync(CancellationToken.None);
        if (p.Version == 0)
        {
            if (interactive) await PushProfileCoreAsync(quiet: false);
            return;
        }
        if (p.Version == _cfg.Account.ProfileVersion)
        {
            if (interactive) Toast(L("本机配置已是最新"));
            return;
        }
        ApplyProfile(p);
        Toast(F("已应用云端配置（版本 {0}，来自「{1}」）", p.Version, p.UpdatedBy));
    }

    void ApplyProfile(CloudProfile p)
    {
        var oldLang = _cfg.Language;
        SharedSettings.Apply(p.Settings, _cfg);
        try
        {
            SharedSettings.ApplySecrets(p.Secrets, DataKey, _cfg);
        }
        catch (CryptographicException)
        {
            Notify(L("云端凭据无法解密"), L("云端的凭据不是用当前账号密钥加密的（账号可能被重置过），请重新填写 WebDAV / S3 密码。"), AlertKind.Warning);
        }
        _cfg.Account.ProfileVersion = p.Version;
        _cfg.Account.LastCloudSettings = p.Settings.ToJsonString();
        _cfgStore.Save(_cfg);
        Log(F("已应用云端配置版本 {0}", p.Version));
        LoadSettingsToUi();
        ApplyTheme();
        _ = RefreshStatusAsync();
        if (_cfg.Language != oldLang) Notify(L("语言已变更"), L("云端配置切换了界面语言，重启程序后生效。"));
    }

    /// <summary>把本机的共享配置推到云端(乐观并发);被其他设备抢先修改时让用户选择以哪边为准。</summary>
    async Task PushProfileAsync(bool quiet)
    {
        if (!CloudActive || _headless) return;
        await _profileGate.WaitAsync();
        try
        {
            await PushProfileCoreAsync(quiet);
        }
        finally
        {
            _profileGate.Release();
        }
    }

    async Task PushProfileCoreAsync(bool quiet)
    {
        if (!CloudActive || _headless) return;
        try
        {
            using var client = NewAccountClient();
            var baseline = _cfg.Account.LastCloudSettings.Length > 0 ? JsonNode.Parse(_cfg.Account.LastCloudSettings) as JsonObject : null;
            var settings = SharedSettings.ToCloud(_cfg, baseline);
            var secrets = SharedSettings.SealSecrets(_cfg, DataKey);
            long version;
            try
            {
                version = await client.PutProfileAsync(settings, secrets, _cfg.Account.ProfileVersion, _cfg.DeviceName, CancellationToken.None);
            }
            catch (AccountException e) when (e.Code == "conflict")
            {
                var latest = await client.GetProfileAsync(CancellationToken.None);
                var choice = await AlertAsync(L("云端配置已被其他设备修改"),
                    F("「{0}」保存了新的配置（版本 {1}）。要以哪边为准？", latest.UpdatedBy, latest.Version),
                    [L("用云端覆盖本机"), L("用本机覆盖云端"), L("暂不处理")], primary: 0, cancel: 2, kind: AlertKind.Warning);
                if (choice == 0)
                {
                    ApplyProfile(latest);
                    return;
                }
                if (choice != 1) return;
                version = await client.PutProfileAsync(SharedSettings.ToCloud(_cfg, latest.Settings), secrets, latest.Version, _cfg.DeviceName, CancellationToken.None);
            }
            _cfg.Account.ProfileVersion = version;
            _cfg.Account.LastCloudSettings = settings.ToJsonString();
            _cfgStore.Save(_cfg);
            UpdateAccountUi();
            Log(F("配置已上传到云端（版本 {0}）", version));
            if (!quiet) Toast(F("配置已上传到云端（版本 {0}）", version));
        }
        catch (AccountException e) when (e.Unauthorized)
        {
            HandleUnauthorized();
        }
        catch (Exception e) when (e is AccountException or HttpRequestException or TaskCanceledException)
        {
            Log(F("上传配置失败：{0}", e.Message));
            if (!quiet) Toast(F("上传配置失败：{0}", e.Message), AlertKind.Warning);
        }
    }

    /// <summary>把本机状态上报给后台的「设备」页(尽力而为,失败不打扰用户)。</summary>
    async Task ReportDeviceAsync()
    {
        if (!CloudActive || _headless) return;
        try
        {
            // 存储没配好(如同步盘路径为空)也照常上报,只是没有同步基线信息
            var st = new CS2Sync.Core.Sync.SyncState();
            try
            {
                using var store = CreateStore();
                st = CreateEngine(store).LoadState();
            }
            catch (Exception ex) when (ex is ArgumentException or IOException) { }
            using var client = NewAccountClient();
            await client.ReportDeviceAsync(new DeviceReport(_cfg.DeviceId, _cfg.DeviceName, Updater.Current.ToString(3), StatState.Text,
                st.LastSyncUtc is { } t ? new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)).ToUnixTimeMilliseconds() : 0,
                st.BaseManifestId ?? ""), CancellationToken.None);
            await client.PutModsAsync(_cfg.DeviceId, _cfg.DeviceName, ModScanner.Scan(_cfg.GameDataPath), CancellationToken.None);
            if (_cfg.Backend == BackendKind.Cloud) _ = RefreshCloudUsageAsync();
        }
        catch (AccountException e) when (e.Unauthorized)
        {
            HandleUnauthorized();
        }
        catch (Exception e)
        {
            Log(F("上报设备状态失败：{0}", e.Message));
        }
    }
}
