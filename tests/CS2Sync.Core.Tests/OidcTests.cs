using System.Net;
using System.Text;
using System.Text.Json;
using CS2Sync.Core.Account;

namespace CS2Sync.Core.Tests;

public class OidcTests
{
    [Fact]
    public void S256MatchesRfc7636Vector()
    {
        Assert.Equal("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM", OidcLoopback.S256("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk"));
    }

    [Fact]
    public async Task LoopbackIgnoresOtherPathsAndReturnsCallbackQuery()
    {
        using var lb = OidcLoopback.Start();
        var wait = lb.WaitAsync(CancellationToken.None);
        using var http = new HttpClient();
        var favicon = await http.GetAsync($"http://127.0.0.1:{lb.Port}/favicon.ico");
        Assert.Equal(HttpStatusCode.NotFound, favicon.StatusCode);
        var resp = await http.GetAsync($"http://127.0.0.1:{lb.Port}/callback?code=a%2Bb&state=s1&error_description=%E4%B8%AD");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var q = await wait;
        Assert.Equal("a+b", q["code"]);
        Assert.Equal("s1", q["state"]);
        Assert.Equal("中", q["error_description"]);
    }

    /// <summary>假后台:只认 api/oidc/exchange,校验 verifier 与 challenge 对得上。</summary>
    sealed class FakeServer : HttpMessageHandler
    {
        public string? Challenge;
        public readonly byte[] DataKey = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            if (req.RequestUri!.AbsolutePath != "/api/oidc/exchange") return new HttpResponseMessage(HttpStatusCode.NotFound);
            var body = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct)).RootElement;
            if (body.GetProperty("code").GetString() != "grant1" || OidcLoopback.S256(body.GetProperty("verifier").GetString()!) != Challenge)
                return Json(HttpStatusCode.Unauthorized, new { error = "oidc_invalid", message = "bad" });
            return Json(HttpStatusCode.OK, new { token = "tok", username = "alice", isAdmin = true, wrappedKey = "", dataKey = Convert.ToBase64String(DataKey) });
        }

        static HttpResponseMessage Json(HttpStatusCode code, object o) =>
            new(code) { Content = new StringContent(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json") };
    }

    [Fact]
    public async Task LoginWithOidcExchangesGrantForSessionAndDataKey()
    {
        var fake = new FakeServer();
        using var client = new AccountClient("https://cs2.test", fake);
        using var browser = new HttpClient();
        var session = await client.LoginWithOidcAsync("pc", uri =>
        {
            // 模拟浏览器:后台认证完跳回本机端口,带上兑换码与原样的 state
            var q = OidcLoopback.ParseQuery(uri.PathAndQuery);
            Assert.Equal("/api/oidc/login", uri.AbsolutePath);
            Assert.Equal("desktop", q["client"]);
            fake.Challenge = q["challenge"];
            _ = browser.GetAsync($"http://127.0.0.1:{q["port"]}/callback?code=grant1&state={q["state"]}");
        }, CancellationToken.None);
        Assert.Equal("alice", session.Username);
        Assert.Equal("tok", session.Token);
        Assert.Equal(fake.DataKey, session.DataKey);
    }

    [Fact]
    public async Task LoginWithOidcRejectsWrongState()
    {
        var fake = new FakeServer();
        using var client = new AccountClient("https://cs2.test", fake);
        using var browser = new HttpClient();
        var e = await Assert.ThrowsAsync<AccountException>(() => client.LoginWithOidcAsync("pc", uri =>
        {
            var q = OidcLoopback.ParseQuery(uri.PathAndQuery);
            fake.Challenge = q["challenge"];
            _ = browser.GetAsync($"http://127.0.0.1:{q["port"]}/callback?code=grant1&state=forged");
        }, CancellationToken.None));
        Assert.Equal("oidc_state", e.Code);
    }
}
