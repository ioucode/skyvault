using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CS2Sync.Core.Account;
using CS2Sync.Core.Config;

namespace CS2Sync.Core.Tests;

public class AccountTests
{
    static readonly JsonElement V = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "crypto-vectors.json"))).RootElement;
    static string S(string k) => V.GetProperty(k).GetString()!;
    static byte[] B(string k) => Convert.FromBase64String(S(k));

    [Fact]
    public void DerivesSameKeysAsReference()
    {
        var (auth, wrap) = CloudCrypto.DeriveLogin(S("password"), S("kdfSalt"), V.GetProperty("iterations").GetInt32());
        Assert.Equal(S("authKey"), Convert.ToBase64String(auth));
        Assert.Equal(S("wrapKey"), Convert.ToBase64String(wrap));
        var (ra, rw) = CloudCrypto.DeriveRecovery(S("recoveryCode").ToLowerInvariant().Replace('-', ' '), S("kdfSalt"));
        Assert.Equal(S("recoveryAuth"), Convert.ToBase64String(ra));
        Assert.Equal(S("recoveryWrap"), Convert.ToBase64String(rw));
    }

    [Fact]
    public void SealIsByteIdenticalWithFixedNonce()
    {
        Assert.Equal(S("wrappedKey"), CloudCrypto.Seal(B("wrapKey"), B("dataKey"), CloudCrypto.AadDataKey, B("nonceWrap")));
        Assert.Equal(S("wrappedKeyRecovery"), CloudCrypto.Seal(B("recoveryWrap"), B("dataKey"), CloudCrypto.AadDataKey, B("nonceRecovery")));
        Assert.Equal(S("sealedSecrets"), CloudCrypto.Seal(B("dataKey"), Encoding.UTF8.GetBytes(S("secretsJson")), CloudCrypto.AadSecrets, B("nonceSecrets")));
    }

    [Fact]
    public void OpensReferenceCiphertextAndRejectsWrongPurpose()
    {
        Assert.Equal(B("dataKey"), CloudCrypto.Open(B("wrapKey"), S("wrappedKey"), CloudCrypto.AadDataKey));
        Assert.ThrowsAny<CryptographicException>(() => CloudCrypto.Open(B("wrapKey"), S("wrappedKey"), CloudCrypto.AadSecrets));
        var cfg = new AppConfig();
        SharedSettings.ApplySecrets(S("sealedSecrets"), B("dataKey"), cfg);
        Assert.Equal("sk-测试", cfg.S3.SecretKey);
        Assert.Equal("p@ss", cfg.WebDav.Password);
    }

    [Fact]
    public void NotesMatchReferenceAndSurviveRoundTrip()
    {
        Assert.Equal(S("sealedNote"), CloudCrypto.Seal(B("dataKey"), Encoding.UTF8.GetBytes(S("noteJson")), CloudCrypto.AadNote, B("nonceNote")));
        var n = CloudNote.Open(7, 123, S("sealedNote"), B("dataKey"));
        Assert.Equal(("家里 WiFi", "密码：correct-horse\n第二行", false), (n.Title, n.Content, n.Broken));
        var again = CloudNote.Open(7, 123, (n with { Content = "改过" }).Seal(B("dataKey")), B("dataKey"));
        Assert.Equal("改过", again.Content);
        Assert.True(CloudNote.Open(7, 123, S("sealedNote"), RandomNumberGenerator.GetBytes(32)).Broken);
    }

    [Fact]
    public void RecoveryCodeFormat() =>
        Assert.Matches("^([ABCDEFGHJKMNPQRSTUVWXYZ2-9]{4}-){7}[ABCDEFGHJKMNPQRSTUVWXYZ2-9]{4}$", CloudCrypto.NewRecoveryCode());

    [Fact]
    public void SharedSettingsRoundTripKeepsLocalOnlyFieldsAndUnknownKeys()
    {
        var a = new AppConfig
        {
            Backend = BackendKind.WebDav, RemoteRoot = "R", EnabledScopes = ["saves"], KeepVersions = 12, Theme = "dark",
            GameDataPath = @"D:\A", DeviceName = "A",
        };
        a.WebDav.Url = "https://dav/";
        a.WebDav.Username = "u";
        a.WebDav.Password = "secret";
        var baseline = new JsonObject { ["futureField"] = 42 };
        var cloud = SharedSettings.ToCloud(a, baseline);
        Assert.Equal(42, cloud["futureField"]!.GetValue<int>());
        Assert.DoesNotContain("secret", cloud.ToJsonString());
        Assert.DoesNotContain("gameDataPath", cloud.ToJsonString(), StringComparison.OrdinalIgnoreCase);

        var b = new AppConfig { GameDataPath = @"E:\B", DeviceName = "B" };
        SharedSettings.Apply(JsonNode.Parse(cloud.ToJsonString())!.AsObject(), b);
        Assert.Equal((BackendKind.WebDav, "R", 12, "dark", "https://dav/"), (b.Backend, b.RemoteRoot, b.KeepVersions, b.Theme, b.WebDav.Url));
        Assert.Equal(new[] { "saves" }, b.EnabledScopes);
        Assert.Equal((@"E:\B", "B"), (b.GameDataPath, b.DeviceName));
    }

    [Fact]
    public void ApplyIgnoresInvalidValues()
    {
        var c = new AppConfig { Parallelism = 4, Theme = "light" };
        SharedSettings.Apply(new JsonObject { ["parallelism"] = 999, ["theme"] = "neon", ["backend"] = "Ftp" }, c);
        Assert.Equal((4, "light", BackendKind.SyncFolder), (c.Parallelism, c.Theme, c.Backend));
    }

    /// <summary>用参考向量扮演服务器:客户端应派生出同样的 authKey 并解开包裹的数据密钥。</summary>
    sealed class FakeServer : HttpMessageHandler
    {
        public string? LoginAuthKey;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var body = req.Content == null ? default : JsonDocument.Parse(await req.Content.ReadAsStringAsync(ct)).RootElement;
            string json = req.RequestUri!.AbsolutePath switch
            {
                "/api/prelogin" => JsonSerializer.Serialize(new { salt = S("kdfSalt"), iterations = V.GetProperty("iterations").GetInt32() }),
                "/api/login" => Login(body),
                "/api/profile" => JsonSerializer.Serialize(new { settings = new { backend = "S3" }, secrets = S("sealedSecrets"), version = 3, updated = 0, updatedBy = "web" }),
                _ => "{}",
            };
            var status = json == "401" ? HttpStatusCode.Unauthorized : HttpStatusCode.OK;
            if (status != HttpStatusCode.OK) json = """{"error":"invalid_credentials","message":"用户名或密码不对"}""";
            return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }

        string Login(JsonElement body)
        {
            LoginAuthKey = body.GetProperty("authKey").GetString();
            if (LoginAuthKey != S("authKey")) return "401";
            return JsonSerializer.Serialize(new { token = "tok", username = "alice", isAdmin = false, wrappedKey = S("wrappedKey") });
        }
    }

    [Fact]
    public async Task LoginDerivesKeysLocallyAndDecryptsProfile()
    {
        var fake = new FakeServer();
        using var client = new AccountClient("https://cs2.example/", fake);
        var session = await client.LoginAsync(" Alice ", S("password"), "pc", CancellationToken.None);
        Assert.Equal(B("dataKey"), session.DataKey);
        Assert.Equal("tok", client.Token);

        var profile = await client.GetProfileAsync(CancellationToken.None);
        var cfg = new AppConfig();
        SharedSettings.Apply(profile.Settings, cfg);
        SharedSettings.ApplySecrets(profile.Secrets, session.DataKey, cfg);
        Assert.Equal((BackendKind.S3, 3L, "sk-测试"), (cfg.Backend, profile.Version, cfg.S3.SecretKey));

        var ex = await Assert.ThrowsAsync<AccountException>(() => client.LoginAsync("alice", "wrong password", "pc", CancellationToken.None));
        Assert.Equal("invalid_credentials", ex.Code);
    }
}

public class JobSplitTests
{
    static AppConfig Cfg(BackendKind saves, string mods) => new() { Backend = saves, ModStorage = mods, EnabledScopes = Scanning.Scopes.DefaultEnabledIds.ToList() };

    [Fact]
    public void SameStorageIsOneCombinedJob()
    {
        var jobs = Cfg(BackendKind.SyncFolder, "same").Jobs();
        var j = Assert.Single(jobs);
        Assert.Equal("all", j.Name);
        Assert.True(j.Filter.Matches(".cache/Mods/mods_subscribed/1_1/a.dll"));
        Assert.True(j.Filter.Matches("Saves/1/a.cok"));
    }

    [Fact]
    public void CloudSavesNeverCarryModFiles()
    {
        var j = Assert.Single(Cfg(BackendKind.Cloud, "same").Jobs());
        Assert.Equal(BackendKind.Cloud, j.Backend);
        Assert.False(j.Filter.Matches(".cache/Mods/mods_subscribed/1_1/a.dll"));
        Assert.False(j.Filter.Matches("Mods/Local/a.dll"));
        Assert.True(j.Filter.Matches("ModsSettings/x.coc"));
        // 显式选了 Cloud 作为 mod 存储也不行
        Assert.Single(Cfg(BackendKind.Cloud, "Cloud").Jobs());
    }

    [Fact]
    public void SeparateModStorageIsASecondJob()
    {
        var jobs = Cfg(BackendKind.Cloud, "SyncFolder").Jobs();
        Assert.Equal(new[] { ("saves", BackendKind.Cloud), ("mods", BackendKind.SyncFolder) }, jobs.Select(j => (j.Name, j.Backend)));
        Assert.True(jobs[1].Filter.Matches("Mods/Local/a.dll"));
        Assert.False(jobs[1].Filter.Matches("Saves/1/a.cok"));
        Assert.Single(Cfg(BackendKind.WebDav, "none").Jobs());
    }

    [Fact]
    public void SyncFolderPathFollowsAccountOnlyWhenItExistsLocally()
    {
        var cloud = new System.Text.Json.Nodes.JsonObject { ["syncFolder"] = new System.Text.Json.Nodes.JsonObject { ["path"] = @"D:\Cloud" } };
        var old = SharedSettings.PathExists;
        try
        {
            var fresh = new AppConfig();
            SharedSettings.PathExists = _ => false;
            SharedSettings.Apply(cloud, fresh);
            Assert.Equal(@"D:\Cloud", fresh.SyncFolder.Path); // 本机没设过:直接采用

            var mine = new AppConfig();
            mine.SyncFolder.Path = @"E:\Mine";
            SharedSettings.Apply(cloud, mine);
            Assert.Equal(@"E:\Mine", mine.SyncFolder.Path); // 云端路径在本机不存在:保留本机

            SharedSettings.PathExists = _ => true;
            SharedSettings.Apply(cloud, mine);
            Assert.Equal(@"D:\Cloud", mine.SyncFolder.Path);
        }
        finally
        {
            SharedSettings.PathExists = old;
        }
    }
}
