using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using CS2Sync.Core.Update;
using static CS2Sync.App.Loc;

namespace CS2Sync.App;

/// <summary>向配置后台检查新版本、下载并按服务器给出的 SHA-256 与大小校验,然后原地替换 exe 重启。</summary>
static class Updater
{
    static readonly HttpClient Http = CreateClient();

    /// <summary>新版本启动参数:<c>--update-from &lt;旧进程号&gt;</c>,新版本启动成功后通知旧进程。</summary>
    public const string UpdateFromArg = "--update-from";

    /// <summary>新版本最多等这么久报告启动成功,超时就当启动失败回滚。</summary>
    public static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(90);

    static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("SkyVault-Updater");
        return http;
    }

    public static Version Current => typeof(App).Assembly.GetName().Version ?? new Version(0, 0, 0);

    /// <summary>有新版返回更新信息,已是最新(或还没有发布)返回 null。未配置后台地址时回退到 GitHub Releases。</summary>
    public static async Task<UpdateInfo?> CheckAsync(string? serverUrl, CancellationToken ct)
    {
        UpdateInfo? info;
        if (!string.IsNullOrWhiteSpace(serverUrl))
        {
            var json = await Http.GetStringAsync(serverUrl.TrimEnd('/') + "/api/update/latest", ct);
            info = ReleaseFeed.ParseLatest(json);
        }
        else
        {
            info = await CheckGitHubAsync(ct);
        }
        return info != null && ReleaseFeed.IsNewer(info.Version, Current) ? info : null;
    }

    static async Task<UpdateInfo?> CheckGitHubAsync(CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{ReleaseFeed.DefaultGitHubRepo}/releases/latest");
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var resp = await Http.SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        resp.EnsureSuccessStatusCode();
        var meta = ReleaseFeed.ParseGitHubLatest(await resp.Content.ReadAsStringAsync(ct));
        if (meta == null) return null;
        string sha;
        if (meta.Sha256Url != null)
        {
            sha = ReleaseFeed.ParseSha256File(await Http.GetStringAsync(meta.Sha256Url, ct));
            if (meta.DigestSha256 != null && !string.Equals(sha, meta.DigestSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("GitHub 资产摘要与 .sha256 文件不一致");
        }
        else
        {
            sha = meta.DigestSha256!;
        }
        return new UpdateInfo(meta.Version, sha, meta.Size, meta.Notes, meta.ExeUrl);
    }

    /// <summary>下载新版本(优先直链或服务器 302),边写边算 SHA-256;与登记的不一致就删除并报错。</summary>
    public static async Task<string> DownloadAsync(string? serverUrl, UpdateInfo u, IProgress<double>? progress, CancellationToken ct)
    {
        var dest = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, "SkyVault.update.exe");
        var url = !string.IsNullOrEmpty(u.DownloadUrl)
            ? u.DownloadUrl
            : $"{serverUrl!.TrimEnd('/')}/api/update/download/{u.Version.ToString(3)}";
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long done = 0;
        using (var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(dest);
            var buf = new byte[1 << 16];
            int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                sha.AppendData(buf, 0, n);
                done += n;
                if (u.Size > 0) progress?.Report(Math.Min(1, (double)done / u.Size));
            }
        }
        if (done != u.Size || Convert.ToHexStringLower(sha.GetHashAndReset()) != u.Sha256)
        {
            File.Delete(dest);
            throw new InvalidDataException(L("下载的文件与服务器登记的 SHA-256 / 大小不一致，已删除，未做任何更改。"));
        }
        return dest;
    }

    static string StartedEventName(int oldPid) => $"CS2CloudSync-UpdateStarted-{oldPid}";

    /// <summary>
    /// 换上新版本并确认它能启动。Windows 允许重命名正在运行的 exe:当前文件改名为 .old,新文件就位,
    /// 带 <see cref="UpdateFromArg"/> 启动新版本,等它报告启动成功。
    /// 新版本提前退出或超时没报告,就结束它、把 .old 改回原名(本进程继续运行)并返回失败原因;成功返回 null。
    /// 必须在 UI 线程调用(单实例互斥量有线程归属)。
    /// </summary>
    public static async Task<string?> ApplyAndVerifyAsync(string newExe)
    {
        var cur = Environment.ProcessPath!;
        var old = cur + ".old";
        using var started = new EventWaitHandle(false, EventResetMode.ManualReset, StartedEventName(Environment.ProcessId));
        File.Move(cur, old, overwrite: true);
        try
        {
            File.Move(newExe, cur);
        }
        catch
        {
            File.Move(old, cur);
            throw;
        }
        App.ReleaseInstance();

        Process? proc = null;
        string? failure;
        try
        {
            var psi = new ProcessStartInfo(cur) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(cur)! };
            psi.ArgumentList.Add(UpdateFromArg);
            psi.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            proc = Process.Start(psi);
            failure = proc == null ? L("新版本没有启动") : await WaitStartedAsync(started, proc);
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException)
        {
            failure = e.Message;
        }
        if (failure == null)
        {
            proc?.Dispose();
            return null;
        }

        try
        {
            if (proc is { HasExited: false })
            {
                proc.Kill(entireProcessTree: true);
                await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or TimeoutException) { }
        finally
        {
            proc?.Dispose();
        }
        File.Move(cur, cur + ".bad", overwrite: true);
        File.Move(old, cur);
        App.ReacquireInstance();
        return failure;
    }

    static async Task<string?> WaitStartedAsync(EventWaitHandle started, Process proc)
    {
        var deadline = DateTime.UtcNow + StartupTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (started.WaitOne(0)) return null;
            if (proc.HasExited) return F("新版本启动后立即退出（退出码 {0}）", proc.ExitCode);
            await Task.Delay(250);
        }
        return started.WaitOne(0) ? null : F("新版本 {0} 秒内没有启动成功", (int)StartupTimeout.TotalSeconds);
    }

    /// <summary>新版本:界面初始化完成后通知启动它的旧进程"启动成功"。</summary>
    public static void SignalStarted(int oldPid)
    {
        try
        {
            using var e = EventWaitHandle.OpenExisting(StartedEventName(oldPid));
            e.Set();
        }
        catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or UnauthorizedAccessException) { }
    }

    /// <summary>把更新结果报给配置后台(匿名,只有版本号、结果和原因),无后台或失败不影响任何事。</summary>
    public static async Task ReportAsync(string? serverUrl, Version from, Version to, bool success, string? reason)
    {
        if (string.IsNullOrWhiteSpace(serverUrl)) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var _ = await Http.PostAsJsonAsync(serverUrl.TrimEnd('/') + "/api/update/report", new
            {
                from = from.ToString(3),
                to = to.ToString(3),
                outcome = success ? "success" : "rolled_back",
                reason = reason ?? "",
            }, cts.Token);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException) { }
    }

    /// <summary>删掉上次更新留下的旧版本/坏版本。刚被旧版本启动(还在确认期)时不能删,旧版本可能要回滚。</summary>
    public static void CleanupOldBinary()
    {
        foreach (var suffix in new[] { ".old", ".bad" })
        {
            try
            {
                var file = Environment.ProcessPath + suffix;
                if (File.Exists(file)) File.Delete(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
