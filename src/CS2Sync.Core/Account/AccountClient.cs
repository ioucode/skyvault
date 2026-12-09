using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CS2Sync.Core.Account;

public sealed class AccountException(HttpStatusCode status, string code, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
    public string Code { get; } = code;
    public bool Unauthorized => Status == HttpStatusCode.Unauthorized && Code == "unauthorized";
}

/// <summary>登录后的会话:令牌给服务器用,数据密钥只在本机(桌面端用 DPAPI 落盘)。</summary>
public sealed record AccountSession(string Token, string Username, bool IsAdmin, byte[] DataKey);

public sealed record CloudProfile(JsonObject Settings, string Secrets, long Version, DateTime? UpdatedUtc, string UpdatedBy);

public sealed record DeviceReport(string DeviceId, string Name, string AppVersion, string State, long LastSync, string LastManifest);

/// <summary>配置后台(server/)的客户端。所有密钥派生与加解密都在本地完成,服务器只见密文。</summary>
public sealed class AccountClient : IDisposable
{
    readonly HttpClient _http;
    /// <summary>直连对象存储(预签名 URL)用,不带后台的认证头。</summary>
    readonly HttpClient _raw;

    public string ServerUrl { get; }

    public AccountClient(string serverUrl, HttpMessageHandler? handler = null)
    {
        if (!Uri.TryCreate(serverUrl.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var baseUri) || baseUri.Scheme is not ("https" or "http"))
            throw new ArgumentException("后台地址无效");
        _http = handler == null ? new HttpClient() : new HttpClient(handler);
        _http.BaseAddress = baseUri;
        _http.Timeout = TimeSpan.FromSeconds(60);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("SkyVault");
        _raw = handler == null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _raw.Timeout = TimeSpan.FromHours(2);
        ServerUrl = baseUri.AbsoluteUri.TrimEnd('/');
    }

    public string? Token { get; set; }

    async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, path.TrimStart('/'));
        if (body != null) req.Content = JsonContent.Create(body);
        if (Token != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        JsonElement json = default;
        try
        {
            if (text.Length > 0) json = JsonDocument.Parse(text).RootElement.Clone();
        }
        catch (JsonException)
        {
            if (resp.IsSuccessStatusCode) throw new AccountException(resp.StatusCode, "bad_response", "后台返回的内容无法解析");
        }
        if (!resp.IsSuccessStatusCode)
        {
            var code = json.ValueKind == JsonValueKind.Object && json.TryGetProperty("error", out var e) ? e.GetString() ?? "" : "http";
            var msg = json.ValueKind == JsonValueKind.Object && json.TryGetProperty("message", out var m) ? m.GetString() ?? "" : $"HTTP {(int)resp.StatusCode}";
            throw new AccountException(resp.StatusCode, code, msg);
        }
        return json;
    }

    static string B64(byte[] b) => Convert.ToBase64String(b);

    async Task<(string Salt, int Iterations)> PreloginAsync(string username, CancellationToken ct)
    {
        var r = await SendAsync(HttpMethod.Post, "api/prelogin", new { username }, ct).ConfigureAwait(false);
        return (r.GetProperty("salt").GetString()!, r.GetProperty("iterations").GetInt32());
    }

    static string Normalize(string username) => username.Trim().ToLowerInvariant();

    AccountSession ToSession(JsonElement r, byte[] dataKey)
    {
        Token = r.GetProperty("token").GetString();
        return new AccountSession(Token!, r.GetProperty("username").GetString()!, r.GetProperty("isAdmin").GetBoolean(), dataKey);
    }

    public async Task<AccountSession> LoginAsync(string username, string password, string device, CancellationToken ct)
    {
        username = Normalize(username);
        var (salt, iter) = await PreloginAsync(username, ct).ConfigureAwait(false);
        var (authKey, wrapKey) = await Task.Run(() => CloudCrypto.DeriveLogin(password, salt, iter), ct).ConfigureAwait(false);
        var r = await SendAsync(HttpMethod.Post, "api/login", new { username, authKey = B64(authKey), device }, ct).ConfigureAwait(false);
        var dataKey = CloudCrypto.Open(wrapKey, r.GetProperty("wrappedKey").GetString()!, CloudCrypto.AadDataKey);
        return ToSession(r, dataKey);
    }

    /// <summary>首次激活:本地生成数据密钥与恢复码。返回的恢复码只此一次,必须展示给用户保存。</summary>
    public async Task<(AccountSession Session, string RecoveryCode)> ActivateAsync(string username, string activationCode, string password,
        string device, CancellationToken ct)
    {
        username = Normalize(username);
        var (salt, iter) = await PreloginAsync(username, ct).ConfigureAwait(false);
        var code = CloudCrypto.NewRecoveryCode();
        var dataKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var (authKey, wrapKey, rcAuth, rcWrap) = await Task.Run(() =>
        {
            var (a, w) = CloudCrypto.DeriveLogin(password, salt, iter);
            var (ra, rw) = CloudCrypto.DeriveRecovery(code, salt);
            return (a, w, ra, rw);
        }, ct).ConfigureAwait(false);
        var r = await SendAsync(HttpMethod.Post, "api/activate", new
        {
            username,
            activationCode,
            authKey = B64(authKey),
            wrappedKey = CloudCrypto.Seal(wrapKey, dataKey, CloudCrypto.AadDataKey),
            wrappedKeyRecovery = CloudCrypto.Seal(rcWrap, dataKey, CloudCrypto.AadDataKey),
            recoveryAuth = B64(rcAuth),
            device,
        }, ct).ConfigureAwait(false);
        return (ToSession(r, dataKey), code);
    }

    /// <summary>凭恢复码重设密码;已保存的凭据不丢,其他设备会被登出。</summary>
    public async Task<AccountSession> RecoverAsync(string username, string recoveryCode, string newPassword, string device, CancellationToken ct)
    {
        username = Normalize(username);
        var (salt, iter) = await PreloginAsync(username, ct).ConfigureAwait(false);
        var (rcAuth, rcWrap) = await Task.Run(() => CloudCrypto.DeriveRecovery(recoveryCode, salt), ct).ConfigureAwait(false);
        var start = await SendAsync(HttpMethod.Post, "api/recover/start", new { username, recoveryAuth = B64(rcAuth) }, ct).ConfigureAwait(false);
        var dataKey = CloudCrypto.Open(rcWrap, start.GetProperty("wrappedKeyRecovery").GetString()!, CloudCrypto.AadDataKey);
        var (authKey, wrapKey) = await Task.Run(() => CloudCrypto.DeriveLogin(newPassword, salt, iter), ct).ConfigureAwait(false);
        var r = await SendAsync(HttpMethod.Post, "api/recover/finish", new
        {
            resetToken = start.GetProperty("resetToken").GetString(),
            authKey = B64(authKey),
            wrappedKey = CloudCrypto.Seal(wrapKey, dataKey, CloudCrypto.AadDataKey),
            device,
        }, ct).ConfigureAwait(false);
        return ToSession(r, dataKey);
    }

    // ── 统一认证(OIDC)登录:服务端托管数据密钥,不用输密码 ──

    /// <summary>后台是否开了统一认证登录。</summary>
    public async Task<bool> OidcEnabledAsync(CancellationToken ct)
    {
        try
        {
            var r = await SendAsync(HttpMethod.Get, "api/oidc/status", null, ct).ConfigureAwait(false);
            return r.TryGetProperty("enabled", out var e) && e.ValueKind == JsonValueKind.True;
        }
        catch (AccountException)
        {
            return false; // 旧版后台没有这个接口
        }
    }

    /// <summary>
    /// 浏览器走统一认证:本机 127.0.0.1 随机端口收回调(RFC 8252),拿一次性兑换码 + PKCE verifier 换会话和数据密钥。
    /// openBrowser 负责打开给出的地址。
    /// </summary>
    public async Task<AccountSession> LoginWithOidcAsync(string device, Action<Uri> openBrowser, CancellationToken ct)
    {
        var verifier = OidcLoopback.RandomUrlToken(32);
        var state = OidcLoopback.RandomUrlToken(16);
        using var loopback = OidcLoopback.Start();
        var query = $"client=desktop&port={loopback.Port}&state={state}&challenge={OidcLoopback.S256(verifier)}";
        openBrowser(new Uri($"{ServerUrl}/api/oidc/login?{query}"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var cb = await loopback.WaitAsync(timeout.Token).ConfigureAwait(false);
        if (cb.TryGetValue("error", out var err))
            throw new AccountException(HttpStatusCode.Unauthorized, "oidc_error", err);
        if (!cb.TryGetValue("state", out var gotState) || gotState != state || !cb.TryGetValue("code", out var code))
            throw new AccountException(HttpStatusCode.BadRequest, "oidc_state", "登录状态不匹配,请重新登录");
        var r = await SendAsync(HttpMethod.Post, "api/oidc/exchange", new { code, verifier, device }, ct).ConfigureAwait(false);
        return ToSession(r, Convert.FromBase64String(r.GetProperty("dataKey").GetString()!));
    }

    /// <summary>密码登录后:后台开了统一认证但还没托管本账号的数据密钥,就交上去。失败不影响登录。</summary>
    public async Task EnsureEscrowAsync(byte[] dataKey, CancellationToken ct)
    {
        try
        {
            var me = await SendAsync(HttpMethod.Get, "api/me", null, ct).ConfigureAwait(false);
            bool Flag(string name) => me.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
            if (Flag("oidc") && !Flag("escrow"))
                await SendAsync(HttpMethod.Put, "api/escrow", new { dataKey = B64(dataKey) }, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is AccountException or HttpRequestException or TaskCanceledException) { }
    }

    public async Task LogoutAsync(CancellationToken ct)
    {
        try
        {
            await SendAsync(HttpMethod.Post, "api/logout", null, ct).ConfigureAwait(false);
        }
        catch (AccountException e) when (e.Unauthorized)
        {
        }
        Token = null;
    }

    public async Task<CloudProfile> GetProfileAsync(CancellationToken ct)
    {
        var r = await SendAsync(HttpMethod.Get, "api/profile", null, ct).ConfigureAwait(false);
        var settings = JsonNode.Parse(r.GetProperty("settings").GetRawText()) as JsonObject ?? new JsonObject();
        var updated = r.TryGetProperty("updated", out var u) && u.GetInt64() > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(u.GetInt64()).UtcDateTime : (DateTime?)null;
        return new CloudProfile(settings, r.GetProperty("secrets").GetString() ?? "", r.GetProperty("version").GetInt64(), updated,
            r.TryGetProperty("updatedBy", out var by) ? by.GetString() ?? "" : "");
    }

    /// <summary>乐观并发写入;云端版本已变则抛 Code == "conflict" 的 <see cref="AccountException"/>。</summary>
    public async Task<long> PutProfileAsync(JsonObject settings, string secrets, long baseVersion, string device, CancellationToken ct)
    {
        var r = await SendAsync(HttpMethod.Put, "api/profile", new { settings, secrets, baseVersion, device }, ct).ConfigureAwait(false);
        return r.GetProperty("version").GetInt64();
    }

    public Task ReportDeviceAsync(DeviceReport d, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, "api/devices", new
        {
            deviceId = d.DeviceId, name = d.Name, appVersion = d.AppVersion, state = d.State, lastSync = d.LastSync, lastManifest = d.LastManifest,
        }, ct);

    // ── 托管存储

    public sealed record StorageUsage(bool Enabled, long Used, long Quota);

    public async Task<StorageUsage> StorageUsageAsync(CancellationToken ct)
    {
        var r = await SendAsync(HttpMethod.Get, "api/storage/usage", null, ct).ConfigureAwait(false);
        var enabled = r.GetProperty("enabled").GetBoolean();
        return new StorageUsage(enabled, enabled ? r.GetProperty("used").GetInt64() : 0, enabled ? r.GetProperty("quota").GetInt64() : 0);
    }

    public async Task<List<Storage.RemoteFile>> StorageListAsync(string dir, CancellationToken ct)
    {
        var r = await SendAsync(HttpMethod.Get, "api/storage/list?dir=" + Uri.EscapeDataString(dir), null, ct).ConfigureAwait(false);
        return r.EnumerateArray().Select(o => new Storage.RemoteFile(o.GetProperty("name").GetString()!, o.GetProperty("size").GetInt64(),
            o.TryGetProperty("updated", out var u) && u.TryGetInt64(out var ms) && ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime : null)).ToList();
    }

    public async Task StorageUploadAsync(string path, Stream content, long size, CancellationToken ct)
    {
        var r = await SendAsync(HttpMethod.Post, "api/storage/upload-url", new { path, size }, ct).ConfigureAwait(false);
        using var body = new StreamContent(content, 1 << 20);
        body.Headers.ContentLength = size;
        body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var resp = await _raw.PutAsync(r.GetProperty("url").GetString(), body, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new AccountException(resp.StatusCode, "upload_failed", $"上传到云端存储失败：HTTP {(int)resp.StatusCode}");
        await SendAsync(HttpMethod.Post, "api/storage/commit", new { path }, ct).ConfigureAwait(false);
    }

    public async Task StorageDownloadAsync(string path, Func<Stream, Task> consume, CancellationToken ct)
    {
        JsonElement r;
        try
        {
            r = await SendAsync(HttpMethod.Post, "api/storage/download-url", new { path }, ct).ConfigureAwait(false);
        }
        catch (AccountException e) when (e.Code == "not_found")
        {
            throw new FileNotFoundException("云端没有这个文件", path);
        }
        using var resp = await _raw.GetAsync(r.GetProperty("url").GetString(), HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new AccountException(resp.StatusCode, "download_failed", $"从云端存储下载失败：HTTP {(int)resp.StatusCode}");
        await using var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await consume(s).ConfigureAwait(false);
    }

    public Task StorageDeleteAsync(string path, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, "api/storage/delete", new { path }, ct);

    // ── Paradox Mods 订阅清单

    public Task PutModsAsync(string deviceId, string deviceName, IEnumerable<SubscribedMod> mods, CancellationToken ct) =>
        SendAsync(HttpMethod.Put, "api/mods", new { deviceId, deviceName, mods = mods.Select(m => new { id = m.Id, version = m.Version }) }, ct);

    public sealed record DeviceMods(string DeviceId, string DeviceName, List<SubscribedMod> Mods);

    public async Task<List<DeviceMods>> GetModsAsync(CancellationToken ct)
    {
        var r = await SendAsync(HttpMethod.Get, "api/mods", null, ct).ConfigureAwait(false);
        return r.EnumerateArray().Select(d => new DeviceMods(d.GetProperty("deviceId").GetString()!, d.GetProperty("deviceName").GetString()!,
            d.GetProperty("mods").ValueKind == JsonValueKind.Array
                ? d.GetProperty("mods").EnumerateArray().Select(m => new SubscribedMod(m.GetProperty("id").GetString()!, m.GetProperty("version").GetString()!)).ToList()
                : [])).ToList();
    }

    // ── 记事本(端到端加密)

    public async Task<List<CloudNote>> ListNotesAsync(byte[] dataKey, CancellationToken ct)
    {
        var r = await SendAsync(HttpMethod.Get, "api/notes", null, ct).ConfigureAwait(false);
        return r.EnumerateArray().Select(n => CloudNote.Open(n.GetProperty("id").GetInt64(), n.GetProperty("updated").GetInt64(),
            n.GetProperty("blob").GetString()!, dataKey)).ToList();
    }

    /// <summary>新建(Id == 0)或修改笔记;被其他设备改过时抛 Code == "conflict"。返回带新 id / updated 的笔记。</summary>
    public async Task<CloudNote> SaveNoteAsync(CloudNote note, byte[] dataKey, CancellationToken ct)
    {
        var blob = note.Seal(dataKey);
        var r = note.Id == 0
            ? await SendAsync(HttpMethod.Post, "api/notes", new { blob }, ct).ConfigureAwait(false)
            : await SendAsync(HttpMethod.Put, $"api/notes/{note.Id}", new { blob, baseUpdated = note.Updated }, ct).ConfigureAwait(false);
        return note with { Id = r.GetProperty("id").GetInt64(), Updated = r.GetProperty("updated").GetInt64() };
    }

    public Task DeleteNoteAsync(long id, CancellationToken ct) => SendAsync(HttpMethod.Delete, $"api/notes/{id}", null, ct);

    public void Dispose()
    {
        _http.Dispose();
        _raw.Dispose();
    }
}
