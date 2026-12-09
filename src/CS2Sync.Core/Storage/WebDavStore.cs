using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml.Linq;

namespace CS2Sync.Core.Storage;

public sealed class WebDavSettings
{
    /// <summary>WebDAV 根地址,例如 https://dav.jianguoyun.com/dav/。</summary>
    public string Url { get; set; } = "";
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
}

public sealed record WebDavPreset(string Name, string UrlTemplate, string Hint);

/// <summary>WebDAV / NAS 存储。只用最基本的 PROPFIND / MKCOL / PUT / GET / DELETE,兼容面最广。</summary>
public sealed class WebDavStore : IRemoteStore
{
    public static readonly IReadOnlyList<WebDavPreset> Presets =
    [
        new("坚果云", "https://dav.jianguoyun.com/dav/", "账号填坚果云邮箱，密码填「安全选项 → 第三方应用管理」生成的应用密码"),
        new("Nextcloud", "https://nextcloud.example.com/remote.php/dav/files/用户名/", "把域名和用户名换成自己的"),
        new("群晖 Synology", "https://nas:5006/", "需先在套件中心安装并启用 WebDAV Server"),
        new("QNAP", "https://nas:5001/", "需在「控制台 → Win/Mac/NFS/WebDAV」中启用 WebDAV"),
        new("TrueNAS", "https://nas:8081/共享名/", "在 Services 里启用 WebDAV 并建立共享"),
        new("OpenMediaVault", "https://nas/webdav/", "需安装 openmediavault-webdav 插件"),
    ];

    const string PropfindBody =
        "<?xml version=\"1.0\" encoding=\"utf-8\"?><d:propfind xmlns:d=\"DAV:\"><d:prop><d:resourcetype/><d:getcontentlength/><d:getlastmodified/></d:prop></d:propfind>";

    static readonly HttpMethod Propfind = new("PROPFIND");
    static readonly HttpMethod Mkcol = new("MKCOL");

    readonly HttpClient _http;
    readonly Uri _base;
    readonly ConcurrentDictionary<string, bool> _madeDirs = new(StringComparer.Ordinal);

    public WebDavStore(WebDavSettings s, string remoteRoot, HttpMessageHandler? handler = null)
    {
        if (!Uri.TryCreate(s.Url.Trim(), UriKind.Absolute, out var server) || server.Scheme is not ("http" or "https"))
            throw new ArgumentException("WebDAV 地址无效，应以 http:// 或 https:// 开头");
        RootPath = RemotePath.Join(remoteRoot);
        var baseText = server.AbsoluteUri.TrimEnd('/') + "/" + (RootPath.Length > 0 ? Escape(RootPath) + "/" : "");
        _base = new Uri(baseText);
        _http = handler == null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromMinutes(30);
        if (!string.IsNullOrEmpty(s.Username))
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{s.Username}:{s.Password}")));
        Server = server;
    }

    Uri Server { get; }
    string RootPath { get; }

    public string DisplayName => $"WebDAV {_base}";
    public string Identity => "webdav:" + _base.AbsoluteUri.ToLowerInvariant();

    static string Escape(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    Uri FileUri(string path) => new(_base, Escape(RemotePath.Join(path)));
    Uri DirUri(string dir) => RemotePath.Join(dir) is { Length: > 0 } d ? new Uri(_base, Escape(d) + "/") : _base;

    static async Task<HttpRequestException> Fail(HttpResponseMessage resp, string what)
    {
        var body = resp.Content == null ? "" : await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (body.Length > 200) body = body[..200];
        var hint = resp.StatusCode == HttpStatusCode.Unauthorized ? "（用户名或密码不对）" : "";
        return new HttpRequestException($"WebDAV {what}失败：HTTP {(int)resp.StatusCode}{hint} {body}".TrimEnd(), null, resp.StatusCode);
    }

    public async Task<IReadOnlyList<RemoteFile>> ListFilesAsync(string dir, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(Propfind, DirUri(dir))
        {
            Content = new StringContent(PropfindBody, Encoding.UTF8, "application/xml"),
        };
        req.Headers.Add("Depth", "1");
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound) return [];
        if ((int)resp.StatusCode != 207 && !resp.IsSuccessStatusCode) throw await Fail(resp, "列目录");
        return ParsePropfind(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }

    /// <summary>解析 multistatus,只返回文件(不含目录),名字取 href 最后一段并解码。</summary>
    internal static List<RemoteFile> ParsePropfind(string xml)
    {
        XNamespace d = "DAV:";
        var list = new List<RemoteFile>();
        foreach (var r in XDocument.Parse(xml).Descendants(d + "response"))
        {
            var href = r.Element(d + "href")?.Value;
            if (string.IsNullOrEmpty(href)) continue;
            var props = r.Elements(d + "propstat")
                .Where(p => p.Element(d + "status")?.Value.Contains(" 200 ") != false)
                .Select(p => p.Element(d + "prop")).Where(p => p != null).ToList();
            if (props.Any(p => p!.Element(d + "resourcetype")?.Element(d + "collection") != null)) continue;
            var path = Uri.TryCreate(href, UriKind.Absolute, out var abs) ? abs.AbsolutePath : href;
            if (path.EndsWith('/')) continue;
            var name = Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);
            long.TryParse(props.Select(p => p!.Element(d + "getcontentlength")?.Value).FirstOrDefault(v => v != null), out var size);
            var modifiedText = props.Select(p => p!.Element(d + "getlastmodified")?.Value).FirstOrDefault(v => v != null);
            DateTime? modified = DateTimeOffset.TryParse(modifiedText, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var lm) ? lm.UtcDateTime : null;
            list.Add(new RemoteFile(name, size, modified));
        }
        return list;
    }

    async Task EnsureDirAsync(string dir, CancellationToken ct)
    {
        var segments = RemotePath.Join(RootPath, dir).Split('/', StringSplitOptions.RemoveEmptyEntries);
        var cur = "";
        foreach (var seg in segments)
        {
            cur = cur.Length == 0 ? seg : cur + "/" + seg;
            if (_madeDirs.ContainsKey(cur)) continue;
            using var req = new HttpRequestMessage(Mkcol, new Uri(Server, Server.AbsolutePath.TrimEnd('/') + "/" + Escape(cur) + "/"));
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            // 201 新建;405 已存在;301/302 有的服务器对已存在目录做重定向
            if (!resp.IsSuccessStatusCode && (int)resp.StatusCode is not (405 or 301 or 302))
                throw await Fail(resp, $"创建目录 {cur} ");
            _madeDirs[cur] = true;
        }
    }

    public async Task UploadFileAsync(string path, string localFile, string sha256, CancellationToken ct)
    {
        var (dir, _) = RemotePath.Split(path);
        await EnsureDirAsync(dir, ct).ConfigureAwait(false);
        await using var fs = File.OpenRead(localFile);
        using var content = new StreamContent(fs, 1 << 20);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Headers.ContentLength = fs.Length;
        using var resp = await _http.PutAsync(FileUri(path), content, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) throw await Fail(resp, "上传");
    }

    public async Task DownloadToAsync(string path, Stream destination, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(FileUri(path), HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound) throw new FileNotFoundException("WebDAV 上不存在该文件", path);
        if (!resp.IsSuccessStatusCode) throw await Fail(resp, "下载");
        await using var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await s.CopyToAsync(destination, ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string path, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Delete, FileUri(path));
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.NotFound) throw await Fail(resp, "删除");
    }

    public void Dispose() => _http.Dispose();
}
