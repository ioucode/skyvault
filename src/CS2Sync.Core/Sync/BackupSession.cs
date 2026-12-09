namespace CS2Sync.Core.Sync;

/// <summary>本地文件被覆盖/删除前先挪进备份目录(同盘 Move 几乎零成本,几 GB 的 mod 也不怕)。</summary>
public sealed class BackupSession(string backupsRoot, string gameRoot, DateTime now)
{
    readonly object _gate = new();
    public string Dir { get; } = Path.Combine(backupsRoot, now.ToString("yyyyMMdd-HHmmss"));
    public int Count { get; private set; }

    public void Preserve(string rel)
    {
        var src = Path.Combine(gameRoot, rel.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(src)) return;
        var dst = Path.Combine(Dir, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        File.Move(src, dst, overwrite: true);
        lock (_gate) Count++;
    }

    public static void Prune(string backupsRoot, int keep)
    {
        if (!Directory.Exists(backupsRoot)) return;
        var dirs = new DirectoryInfo(backupsRoot).GetDirectories().OrderByDescending(d => d.Name, StringComparer.Ordinal).Skip(keep);
        foreach (var d in dirs)
        {
            try { d.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
