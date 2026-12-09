using System.Net;
using System.Text;
using CS2Sync.Core.Scanning;
using CS2Sync.Core.Storage;
using CS2Sync.Core.Sync;

namespace CS2Sync.Core.Tests;

public sealed class WebDavTests : IDisposable
{
    readonly string _tmp = Path.Combine(Path.GetTempPath(), "cs2sync-dav-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_tmp, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public void ParsesMultistatusSkippingCollectionsAndDecodingNames()
    {
        const string xml = """
        <?xml version="1.0"?>
        <d:multistatus xmlns:d="DAV:">
          <d:response><d:href>/remote.php/dav/files/me/CS2/manifests/</d:href>
            <d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
          <d:response><d:href>https://host/remote.php/dav/files/me/CS2/manifests/a%20b.json.gz</d:href>
            <d:propstat><d:prop><d:resourcetype/><d:getcontentlength>123</d:getcontentlength></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
          <d:response><d:href>/remote.php/dav/files/me/CS2/manifests/%E5%AD%98%E6%A1%A3.cok</d:href>
            <d:propstat><d:prop><d:getcontentlength>7</d:getcontentlength></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat>
            <d:propstat><d:prop><d:resourcetype/></d:prop><d:status>HTTP/1.1 404 Not Found</d:status></d:propstat></d:response>
        </d:multistatus>
        """;
        var files = WebDavStore.ParsePropfind(xml);
        Assert.Equal(new[] { ("a b.json.gz", 123L), ("存档.cok", 7L) }, files.Select(f => (f.Name, f.Size)));
    }

    /// <summary>够用的内存 WebDAV 服务器:MKCOL 要求父目录存在,PUT 要求目录存在。</summary>
    sealed class FakeDav : HttpMessageHandler
    {
        public readonly Dictionary<string, byte[]> Files = new(StringComparer.Ordinal);
        public readonly HashSet<string> Dirs = new(StringComparer.Ordinal) { "/dav/" };
        public string? SeenAuth;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            SeenAuth = req.Headers.Authorization?.ToString();
            var path = Uri.UnescapeDataString(req.RequestUri!.AbsolutePath);
            string Parent(string p) => p.TrimEnd('/')[..(p.TrimEnd('/').LastIndexOf('/') + 1)];
            switch (req.Method.Method)
            {
                case "MKCOL":
                    if (Dirs.Contains(path)) return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
                    if (!Dirs.Contains(Parent(path))) return new HttpResponseMessage(HttpStatusCode.Conflict);
                    Dirs.Add(path);
                    return new HttpResponseMessage(HttpStatusCode.Created);
                case "PUT":
                    if (!Dirs.Contains(Parent(path))) return new HttpResponseMessage(HttpStatusCode.Conflict);
                    Files[path] = await req.Content!.ReadAsByteArrayAsync(ct);
                    return new HttpResponseMessage(HttpStatusCode.Created);
                case "GET":
                    return Files.TryGetValue(path, out var data)
                        ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) }
                        : new HttpResponseMessage(HttpStatusCode.NotFound);
                case "DELETE":
                    return new HttpResponseMessage(Files.Remove(path) ? HttpStatusCode.NoContent : HttpStatusCode.NotFound);
                case "PROPFIND":
                    if (!Dirs.Contains(path)) return new HttpResponseMessage(HttpStatusCode.NotFound);
                    var sb = new StringBuilder("<d:multistatus xmlns:d=\"DAV:\">");
                    sb.Append($"<d:response><d:href>{Uri.EscapeDataString(path).Replace("%2F", "/")}</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>");
                    foreach (var (fp, bytes) in Files.Where(f => Parent(f.Key) == path))
                        sb.Append($"<d:response><d:href>{Uri.EscapeDataString(fp).Replace("%2F", "/")}</d:href><d:propstat><d:prop><d:resourcetype/><d:getcontentlength>{bytes.Length}</d:getcontentlength></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>");
                    sb.Append("</d:multistatus>");
                    return new HttpResponseMessage((HttpStatusCode)207) { Content = new StringContent(sb.ToString(), Encoding.UTF8, "application/xml") };
                default:
                    return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
            }
        }
    }

    [Fact]
    public async Task SyncRoundTripsThroughWebDav()
    {
        var dav = new FakeDav();
        var settings = new WebDavSettings { Url = "https://nas.example/dav/", Username = "u", Password = "p" };

        async Task<SyncResult> Sync(string device, string root)
        {
            var engine = new SyncEngine(new WebDavStore(settings, "CS2 同步", dav), new SyncOptions
            {
                GameDataRoot = root,
                Filter = ScopeFilter.Create(Scopes.DefaultEnabledIds),
                DeviceId = device.PadRight(8, '0'),
                DeviceName = device,
                StateDir = Path.Combine(_tmp, device, "state"),
                IsGameRunning = () => false,
            });
            var preview = await engine.PreviewAsync(SyncMode.Auto, CancellationToken.None);
            return await engine.ExecuteAsync(preview, null, CancellationToken.None);
        }

        var a = Path.Combine(_tmp, "A", "game");
        Directory.CreateDirectory(Path.Combine(a, "Saves", "1"));
        File.WriteAllText(Path.Combine(a, "Saves", "1", "城市.cok"), "city");
        var r1 = await Sync("A", a);
        Assert.Equal(1, r1.Uploaded);
        Assert.StartsWith("Basic ", dav.SeenAuth);
        Assert.Contains("/dav/CS2 同步/manifests/", dav.Dirs);

        var b = Path.Combine(_tmp, "B", "game");
        Directory.CreateDirectory(b);
        var r2 = await Sync("B", b);
        Assert.Equal(1, r2.Downloaded);
        Assert.Equal("city", File.ReadAllText(Path.Combine(b, "Saves", "1", "城市.cok")));
    }

    [Fact]
    public void RejectsBadUrl() =>
        Assert.Throws<ArgumentException>(() => new WebDavStore(new WebDavSettings { Url = "ftp://x" }, "r"));
}
