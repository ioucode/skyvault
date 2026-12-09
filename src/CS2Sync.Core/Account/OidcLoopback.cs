using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace CS2Sync.Core.Account;

/// <summary>
/// 统一认证登录的本机回调:在 127.0.0.1 随机端口等浏览器跳回 /callback?code=…&amp;state=…。
/// 用 TcpListener 手动解析这一条请求,免得 HttpListener 在非管理员账号下要配 URL ACL。
/// </summary>
public sealed class OidcLoopback : IDisposable
{
    readonly TcpListener _listener;

    OidcLoopback(TcpListener listener) => _listener = listener;

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public static OidcLoopback Start()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return new OidcLoopback(l);
    }

    public static string RandomUrlToken(int bytes) => Base64Url(RandomNumberGenerator.GetBytes(bytes));

    public static string S256(string verifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>等到 /callback 的请求,返回查询参数;别的路径(如 favicon)回 404 继续等。</summary>
    public async Task<Dictionary<string, string>> WaitAsync(CancellationToken ct)
    {
        while (true)
        {
            using var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            await using var stream = client.GetStream();
            var target = await ReadRequestTargetAsync(stream, ct).ConfigureAwait(false);
            if (target == null || !target.StartsWith("/callback", StringComparison.Ordinal))
            {
                await WriteAsync(stream, "404 Not Found", "", ct).ConfigureAwait(false);
                continue;
            }
            var query = ParseQuery(target);
            var ok = !query.ContainsKey("error");
            await WriteAsync(stream, "200 OK", Page(ok ? "登录完成,可以关闭这个页面回到天际存档箱。" : "登录没有完成:" + query["error"]), ct)
                .ConfigureAwait(false);
            return query;
        }
    }

    static async Task<string?> ReadRequestTargetAsync(NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[8192];
        var len = 0;
        while (len < buf.Length)
        {
            var n = await stream.ReadAsync(buf.AsMemory(len), ct).ConfigureAwait(false);
            if (n == 0) break;
            len += n;
            if (Encoding.ASCII.GetString(buf, 0, len).Contains("\r\n\r\n", StringComparison.Ordinal)) break;
        }
        var line = Encoding.ASCII.GetString(buf, 0, len).Split("\r\n", 2)[0]; // GET /callback?… HTTP/1.1
        var parts = line.Split(' ');
        return parts.Length >= 2 && parts[0] == "GET" ? parts[1] : null;
    }

    public static Dictionary<string, string> ParseQuery(string target)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var i = target.IndexOf('?');
        if (i < 0) return result;
        foreach (var pair in target[(i + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Split('=', 2);
            var key = Uri.UnescapeDataString(kv[0].Replace('+', ' '));
            var value = kv.Length > 1 ? Uri.UnescapeDataString(kv[1].Replace('+', ' ')) : "";
            result[key] = value;
        }
        return result;
    }

    static string Page(string message) =>
        "<!doctype html><meta charset=utf-8><title>天际存档箱</title>" +
        "<body style=\"font-family:system-ui,sans-serif;display:grid;place-items:center;height:90vh\"><p>" +
        WebUtility.HtmlEncode(message) + "</p></body>";

    static async Task WriteAsync(NetworkStream stream, string status, string html, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(html);
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\nCache-Control: no-store\r\n\r\n");
        await stream.WriteAsync(head, ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
    }

    public void Dispose() => _listener.Stop();
}
