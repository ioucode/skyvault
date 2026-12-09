using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CS2Sync.Core.Account;
using CS2Sync.Core.Config;
using CS2Sync.Core.Scanning;
using CS2Sync.Core.Storage;
using CS2Sync.Core.Sync;

namespace CS2Sync.Core.Tests;

public sealed class CloudStoreTests : IDisposable
{
    readonly string _tmp = Path.Combine(Path.GetTempPath(), "skyvault-cloud-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_tmp, recursive: true); }
        catch (IOException) { }
    }

    static byte[] Encrypt(byte[] plain, byte[] key)
    {
        using var o = new MemoryStream();
        BlobCipher.EncryptAsync(new MemoryStream(plain), o, key, CancellationToken.None).GetAwaiter().GetResult();
        return o.ToArray();
    }

    static byte[] Decrypt(byte[] cipher, byte[] key)
    {
        using var o = new MemoryStream();
        BlobCipher.DecryptAsync(new MemoryStream(cipher), o, key, CancellationToken.None).GetAwaiter().GetResult();
        return o.ToArray();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(BlobCipher.ChunkSize - 1)]
    [InlineData(BlobCipher.ChunkSize)]
    [InlineData(BlobCipher.ChunkSize + 1)]
    [InlineData(3 * BlobCipher.ChunkSize + 12345)]
    public void BlobCipherRoundTripsAndLengthsAgree(int size)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var plain = RandomNumberGenerator.GetBytes(size);
        var cipher = Encrypt(plain, key);
        Assert.Equal(BlobCipher.CipherLength(size), cipher.Length);
        Assert.Equal(size, BlobCipher.PlainLength(cipher.Length));
        Assert.Equal(plain, Decrypt(cipher, key));
    }

    [Fact]
    public void BlobCipherRejectsTamperingTruncationAndWrongKey()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var cipher = Encrypt(RandomNumberGenerator.GetBytes(2 * BlobCipher.ChunkSize + 10), key);
        var flipped = (byte[])cipher.Clone();
        flipped[100] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => Decrypt(flipped, key));
        // 恰好截掉最后一整块:前两块本身完好,但没有"最后一块"标记
        Assert.ThrowsAny<CryptographicException>(() => Decrypt(cipher[..^(10 + 16)], key));
        Assert.ThrowsAny<CryptographicException>(() => Decrypt(cipher, RandomNumberGenerator.GetBytes(32)));
    }

    /// <summary>假的配置后台 + 假的 R2:实现存储相关接口,对象存在内存里。</summary>
    sealed class FakeCloud : HttpMessageHandler
    {
        public readonly Dictionary<string, byte[]> R2 = new();
        readonly HashSet<string> _committed = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var uri = req.RequestUri!;
            if (uri.Host == "r2.test")
            {
                var key = Uri.UnescapeDataString(uri.AbsolutePath);
                if (req.Method == HttpMethod.Put)
                {
                    R2[key] = await req.Content!.ReadAsByteArrayAsync(ct);
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }
                return R2.TryGetValue(key, out var data)
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) }
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            var body = req.Content == null ? default : JsonDocument.Parse(await req.Content.ReadAsStringAsync(ct)).RootElement;
            string Path() => body.GetProperty("path").GetString()!;
            object? result = uri.AbsolutePath switch
            {
                "/api/storage/upload-url" => new { url = "https://r2.test/users/1/" + Path() },
                "/api/storage/commit" => Commit(Path()),
                "/api/storage/download-url" => _committed.Contains(Path()) ? new { url = "https://r2.test/users/1/" + Path() } : null,
                "/api/storage/delete" => Delete(Path()),
                "/api/storage/list" => List(Uri.UnescapeDataString(uri.Query.Split("dir=")[1])),
                _ => new { },
            };
            if (result == null)
                return new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("""{"error":"not_found","message":"云端没有这个文件"}""", Encoding.UTF8, "application/json"),
                };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(result), Encoding.UTF8, "application/json") };
        }

        object Commit(string path)
        {
            _committed.Add(path);
            return new { size = R2["/users/1/" + path].Length };
        }

        object Delete(string path)
        {
            _committed.Remove(path);
            R2.Remove("/users/1/" + path);
            return new { ok = true };
        }

        object List(string dir) => _committed.Where(p => p.StartsWith(dir + "/") && !p[(dir.Length + 1)..].Contains('/'))
            .Select(p => new { name = p[(dir.Length + 1)..], size = R2["/users/1/" + p].Length }).ToArray();
    }

    [Fact]
    public async Task TwoDevicesSyncThroughCloudAccountWithEncryptedObjects()
    {
        var fake = new FakeCloud();
        var dataKey = RandomNumberGenerator.GetBytes(32);

        SyncEngine Device(string name)
        {
            var client = new AccountClient("https://cs2.test/", fake) { Token = "tok" };
            var cfg = new AppConfig { Backend = BackendKind.Cloud, EnabledScopes = Scopes.DefaultEnabledIds.ToList() };
            return new SyncEngine(new CloudAccountStore(client, dataKey, "alice"), new SyncOptions
            {
                GameDataRoot = System.IO.Path.Combine(_tmp, name, "game"),
                Filter = cfg.CreateFilter(),
                DeviceId = name.PadRight(8, '0'),
                DeviceName = name,
                StateDir = System.IO.Path.Combine(_tmp, name, "state"),
                IsGameRunning = () => false,
            });
        }

        void Write(string device, string rel, string content)
        {
            var f = System.IO.Path.Combine(_tmp, device, "game", rel);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(f)!);
            File.WriteAllText(f, content);
        }

        Write("A", "Saves/1/城市.cok", "a big city");
        Write("A", ".cache/Mods/mods_subscribed/75863_2/Mod.dll", "paradox mod");
        Directory.CreateDirectory(System.IO.Path.Combine(_tmp, "B", "game"));

        var a = Device("A");
        var r1 = await a.ExecuteAsync(await a.PreviewAsync(SyncMode.Auto, CancellationToken.None), null, CancellationToken.None);
        Assert.Equal(1, r1.Uploaded); // Paradox mod 不上传
        Assert.DoesNotContain(fake.R2.Values, v => Encoding.UTF8.GetString(v).Contains("big city"));

        var b = Device("B");
        var r2 = await b.ExecuteAsync(await b.PreviewAsync(SyncMode.Auto, CancellationToken.None), null, CancellationToken.None);
        Assert.Equal(1, r2.Downloaded);
        Assert.Equal("a big city", File.ReadAllText(System.IO.Path.Combine(_tmp, "B", "game", "Saves", "1", "城市.cok")));

        var verify = await b.Repo.VerifyAsync(null, CancellationToken.None);
        Assert.Equal((0, 0), (verify.Missing, verify.SizeMismatch));
    }

    [Fact]
    public void ScansSubscribedModFolders()
    {
        var root = System.IO.Path.Combine(_tmp, "game");
        foreach (var d in new[] { "75863_2", "123_10", "not-a-mod", "9_x" })
            Directory.CreateDirectory(System.IO.Path.Combine(root, ".cache", "Mods", "mods_subscribed", d));
        var mods = ModScanner.Scan(root);
        Assert.Equal(new[] { ("123", "10"), ("75863", "2") }, mods.Select(m => (m.Id, m.Version)));
        Assert.Equal("https://mods.paradoxplaza.com/mods/123/Windows", mods[0].Url);
    }
}
