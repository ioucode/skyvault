namespace CS2Sync.Core.Storage;

/// <param name="Modified">最后写入时间(UTC);存储不提供时为 null。清理旧版本时用来避开刚上传的文件。</param>
public sealed record RemoteFile(string Name, long Size, DateTime? Modified = null);

/// <summary>
/// 云端存储抽象。路径均为相对存储根、'/' 分隔。
/// 同步层只写入不可变对象(按内容寻址的 blob + 唯一命名的清单),从不覆盖已有文件。
/// </summary>
public interface IRemoteStore : IDisposable
{
    string DisplayName { get; }

    /// <summary>用来区分不同云端目标的稳定标识(本地同步状态按它隔离)。</summary>
    string Identity { get; }

    /// <summary>列出目录下的文件(不含子目录);目录不存在返回空。</summary>
    Task<IReadOnlyList<RemoteFile>> ListFilesAsync(string dir, CancellationToken ct);

    Task UploadFileAsync(string path, string localFile, string sha256, CancellationToken ct);

    Task DownloadToAsync(string path, Stream destination, CancellationToken ct);

    Task DeleteAsync(string path, CancellationToken ct);
}

public static class RemotePath
{
    public static string Join(params string[] parts) =>
        string.Join('/', parts.SelectMany(p => p.Split('/', StringSplitOptions.RemoveEmptyEntries)));

    public static (string Dir, string Name) Split(string path)
    {
        var norm = Join(path);
        var i = norm.LastIndexOf('/');
        return i < 0 ? ("", norm) : (norm[..i], norm[(i + 1)..]);
    }
}
