using CS2Sync.Core.Account;

namespace CS2Sync.Core.Storage;

/// <summary>
/// 「云端账号」存储:配置后台签发预签名 URL,文件直连对象存储(R2)。
/// 内容在本地用账号数据密钥分块加密后才上传;列目录报告的是明文大小,与清单一致。
/// </summary>
public sealed class CloudAccountStore(AccountClient client, byte[] dataKey, string username) : IRemoteStore
{
    public string DisplayName => $"云端账号 {username}";
    public string Identity => $"cloud:{username}@{client.ServerUrl}".ToLowerInvariant();

    public async Task<IReadOnlyList<RemoteFile>> ListFilesAsync(string dir, CancellationToken ct)
    {
        var list = await client.StorageListAsync(RemotePath.Join(dir), ct).ConfigureAwait(false);
        return list.Select(f => f with { Size = BlobCipher.PlainLength(f.Size) }).ToList();
    }

    public async Task UploadFileAsync(string path, string localFile, string sha256, CancellationToken ct)
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"skyvault-{Guid.NewGuid():N}.enc");
        try
        {
            await using (var src = File.OpenRead(localFile))
            await using (var dst = File.Create(tmp))
                await BlobCipher.EncryptAsync(src, dst, dataKey, ct).ConfigureAwait(false);
            await using var enc = File.OpenRead(tmp);
            await client.StorageUploadAsync(RemotePath.Join(path), enc, enc.Length, ct).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(tmp);
        }
    }

    public Task DownloadToAsync(string path, Stream destination, CancellationToken ct) =>
        client.StorageDownloadAsync(RemotePath.Join(path), s => BlobCipher.DecryptAsync(s, destination, dataKey, ct), ct);

    public Task DeleteAsync(string path, CancellationToken ct) => client.StorageDeleteAsync(RemotePath.Join(path), ct);

    public void Dispose() => client.Dispose();
}
