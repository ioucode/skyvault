using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Transfer;

namespace CS2Sync.Core.Storage;

public sealed class S3Settings
{
    public string Endpoint { get; set; } = "";
    public string Region { get; set; } = "auto";
    public string Bucket { get; set; } = "";
    public string AccessKey { get; set; } = "";
    public string SecretKey { get; set; } = "";
    public bool ForcePathStyle { get; set; } = true;
}

/// <summary>S3 兼容存储(AWS S3 / Cloudflare R2 / MinIO 等)。</summary>
public sealed class S3Store : IRemoteStore
{
    readonly AmazonS3Client _client;
    readonly TransferUtility _transfer;
    readonly string _bucket;
    readonly string _prefix;
    readonly string _endpoint;

    public S3Store(S3Settings s, string remoteRoot)
    {
        if (string.IsNullOrWhiteSpace(s.Bucket)) throw new ArgumentException("未设置 S3 Bucket");
        if (string.IsNullOrWhiteSpace(s.AccessKey) || string.IsNullOrWhiteSpace(s.SecretKey))
            throw new ArgumentException("未设置 S3 AccessKey/SecretKey");
        var region = string.IsNullOrWhiteSpace(s.Region) ? "auto" : s.Region.Trim();
        var cfg = new AmazonS3Config
        {
            ForcePathStyle = s.ForcePathStyle,
            // R2/MinIO 等不支持新版 SDK 默认附加的 CRC 校验头
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
            Timeout = TimeSpan.FromMinutes(30),
        };
        if (!string.IsNullOrWhiteSpace(s.Endpoint))
        {
            cfg.ServiceURL = s.Endpoint.Trim();
            cfg.AuthenticationRegion = region;
        }
        else
        {
            cfg.RegionEndpoint = Amazon.RegionEndpoint.GetBySystemName(region == "auto" ? "us-east-1" : region);
        }
        _client = new AmazonS3Client(new BasicAWSCredentials(s.AccessKey.Trim(), s.SecretKey.Trim()), cfg);
        _transfer = new TransferUtility(_client);
        _bucket = s.Bucket.Trim();
        _prefix = RemotePath.Join(remoteRoot);
        _endpoint = string.IsNullOrWhiteSpace(s.Endpoint) ? "aws:" + region : s.Endpoint.Trim().TrimEnd('/');
    }

    public string DisplayName => $"S3 {_endpoint}/{_bucket}/{_prefix}";
    public string Identity => $"s3:{_endpoint}/{_bucket}/{_prefix}".ToLowerInvariant();

    string Key(string path) => RemotePath.Join(_prefix, path);

    public async Task<IReadOnlyList<RemoteFile>> ListFilesAsync(string dir, CancellationToken ct)
    {
        var prefix = Key(dir);
        if (prefix.Length > 0) prefix += "/";
        var list = new List<RemoteFile>();
        string? token = null;
        do
        {
            var resp = await _client.ListObjectsV2Async(new ListObjectsV2Request
            {
                BucketName = _bucket,
                Prefix = prefix,
                Delimiter = "/",
                ContinuationToken = token,
            }, ct).ConfigureAwait(false);
            foreach (var o in resp.S3Objects ?? [])
            {
                var name = o.Key[prefix.Length..];
                if (name.Length > 0) list.Add(new RemoteFile(name, o.Size ?? 0, o.LastModified?.ToUniversalTime()));
            }
            token = resp.IsTruncated == true ? resp.NextContinuationToken : null;
        } while (token != null);
        return list;
    }

    public Task UploadFileAsync(string path, string localFile, string sha256, CancellationToken ct) =>
        _transfer.UploadAsync(new TransferUtilityUploadRequest
        {
            BucketName = _bucket,
            Key = Key(path),
            FilePath = localFile,
            ContentType = "application/octet-stream",
        }, ct);

    public async Task DownloadToAsync(string path, Stream destination, CancellationToken ct)
    {
        using var resp = await _client.GetObjectAsync(_bucket, Key(path), ct).ConfigureAwait(false);
        await resp.ResponseStream.CopyToAsync(destination, ct).ConfigureAwait(false);
    }

    public Task DeleteAsync(string path, CancellationToken ct) =>
        _client.DeleteObjectAsync(_bucket, Key(path), ct);

    public void Dispose()
    {
        _transfer.Dispose();
        _client.Dispose();
    }
}
