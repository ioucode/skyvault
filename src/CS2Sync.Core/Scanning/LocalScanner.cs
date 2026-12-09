using System.Collections.Concurrent;
using CS2Sync.Core.Model;

namespace CS2Sync.Core.Scanning;

public static class LocalScanner
{
    public static async Task<Dictionary<string, FileEntry>> ScanAsync(
        string root, ScopeFilter filter, HashCache cache, IProgress<SyncProgress>? progress, CancellationToken ct)
    {
        if (!Directory.Exists(root)) return FileMap.Create();

        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            // 默认会跳过 Hidden/System,而 .cache 之类目录可能带隐藏属性
            AttributesToSkip = FileAttributes.None,
        };
        var files = new List<(string Rel, FileInfo Info)>();
        foreach (var full in Directory.EnumerateFiles(root, "*", opts))
        {
            ct.ThrowIfCancellationRequested();
            var rel = Path.GetRelativePath(root, full).Replace('\\', '/');
            if (filter.Matches(rel)) files.Add((rel, new FileInfo(full)));
        }

        var result = new ConcurrentDictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
        var done = 0;
        var parallel = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8),
            CancellationToken = ct,
        };
        await Parallel.ForEachAsync(files, parallel, async (f, token) =>
        {
            FileInfo fi = f.Info;
            fi.Refresh();
            if (!fi.Exists) return;
            var size = fi.Length;
            var mtime = fi.LastWriteTimeUtc.Ticks;
            var hash = cache.TryGet(f.Rel, size, mtime);
            if (hash == null)
            {
                hash = await Hashing.Sha256FileAsync(fi.FullName, token).ConfigureAwait(false);
                cache.Set(f.Rel, size, mtime, hash);
            }
            result[f.Rel] = new FileEntry(f.Rel, hash, size, mtime);
            var d = Interlocked.Increment(ref done);
            progress?.Report(new SyncProgress("扫描本地文件", d, files.Count, f.Rel));
        }).ConfigureAwait(false);

        return new Dictionary<string, FileEntry>(result, StringComparer.OrdinalIgnoreCase);
    }
}
