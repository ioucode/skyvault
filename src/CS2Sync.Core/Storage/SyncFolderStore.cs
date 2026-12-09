namespace CS2Sync.Core.Storage;

/// <summary>
/// 存到网盘客户端的本地同步目录(中国移动云盘 PC 版、坚果云、OneDrive 等),由网盘客户端负责上传/下载。
/// 所有写入都是新文件(先写 .uploading 再改名),从不覆盖已有文件,因此不会触发网盘的冲突副本。
/// </summary>
public sealed class SyncFolderStore : IRemoteStore
{
    const string PartialSuffix = ".uploading";
    readonly string _root;

    public SyncFolderStore(string folder, string remoteRoot)
    {
        if (string.IsNullOrWhiteSpace(folder)) throw new ArgumentException("未设置同步盘文件夹");
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException($"同步盘文件夹不存在：{folder}");
        _root = Path.GetFullPath(Path.Combine(folder, RemotePath.Join(remoteRoot)));
    }

    public string DisplayName => $"同步盘 {_root}";
    public string Identity => "folder:" + _root.ToLowerInvariant();

    string Full(string path) => Path.Combine(_root, RemotePath.Join(path).Replace('/', Path.DirectorySeparatorChar));

    public Task<IReadOnlyList<RemoteFile>> ListFilesAsync(string dir, CancellationToken ct)
    {
        var full = Full(dir);
        IReadOnlyList<RemoteFile> list = Directory.Exists(full)
            ? new DirectoryInfo(full).GetFiles()
                .Where(f => !f.Name.EndsWith(PartialSuffix, StringComparison.Ordinal))
                .Select(f => new RemoteFile(f.Name, f.Length, f.LastWriteTimeUtc)).ToList()
            : [];
        return Task.FromResult(list);
    }

    public async Task UploadFileAsync(string path, string localFile, string sha256, CancellationToken ct)
    {
        var dest = Full(path);
        // 按内容寻址的 blob 已存在就不必再写一遍(免得网盘客户端重新上传)
        if (File.Exists(dest) && new FileInfo(dest).Length == new FileInfo(localFile).Length) return;
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        var tmp = dest + PartialSuffix;
        await using (var src = File.OpenRead(localFile))
        await using (var dst = File.Create(tmp))
            await src.CopyToAsync(dst, ct).ConfigureAwait(false);
        File.Move(tmp, dest, overwrite: true);
    }

    public async Task DownloadToAsync(string path, Stream destination, CancellationToken ct)
    {
        var full = Full(path);
        if (!File.Exists(full))
            throw new FileNotFoundException(
                $"同步盘里还没有 {path}：另一台电脑的网盘客户端可能还没上传完，或本机网盘客户端还没下载完。请等网盘同步完成后再试。", path);
        await using var src = File.OpenRead(full);
        await src.CopyToAsync(destination, ct).ConfigureAwait(false);
    }

    public Task DeleteAsync(string path, CancellationToken ct)
    {
        var full = Full(path);
        if (File.Exists(full)) File.Delete(full);
        return Task.CompletedTask;
    }

    public void Dispose() { }
}
