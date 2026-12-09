using System.Text.Json;
using CS2Sync.Core.Scanning;

namespace CS2Sync.Core.Backups;

/// <summary>
/// 游戏中存档快照:只看 Saves/,只拷贝自上次快照以来变过、且已经写完(一段时间没再变)的文件。
/// </summary>
public sealed class SnapshotService(string stateDir, string gameRoot)
{
    static readonly ScopeFilter SavesOnly = new(["Saves/**"], Scopes.GlobalExcludes);

    public sealed record Item(string Path, long Size, long MTimeTicks);

    sealed class Meta
    {
        public DateTime CreatedUtc { get; set; }
        public string Reason { get; set; } = "";
        public List<Item> Files { get; set; } = [];
        /// <summary>拍照时 Saves/ 的完整状态,用来判断下一次哪些文件变了。</summary>
        public List<Item> State { get; set; } = [];
    }

    string Root => LocalBackups.SnapshotsDir(stateDir);

    public static string? ReadReason(string metaFile)
    {
        try { return JsonSerializer.Deserialize<Meta>(File.ReadAllText(metaFile))?.Reason; }
        catch (Exception e) when (e is IOException or JsonException) { return null; }
    }

    Dictionary<string, Item> Scan()
    {
        var map = new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase);
        var saves = Path.Combine(gameRoot, "Saves");
        if (!Directory.Exists(saves)) return map;
        foreach (var fi in new DirectoryInfo(saves).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
        {
            var rel = Path.GetRelativePath(gameRoot, fi.FullName).Replace('\\', '/');
            if (SavesOnly.Matches(rel)) map[rel] = new Item(rel, fi.Length, fi.LastWriteTimeUtc.Ticks);
        }
        return map;
    }

    Dictionary<string, Item> LastState()
    {
        if (!Directory.Exists(Root)) return new(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in new DirectoryInfo(Root).GetDirectories().OrderByDescending(d => d.Name, StringComparer.Ordinal))
        {
            var meta = Path.Combine(dir.FullName, LocalBackups.MetaFile);
            if (!File.Exists(meta)) continue;
            try
            {
                var m = JsonSerializer.Deserialize<Meta>(File.ReadAllText(meta));
                if (m != null) return m.State.ToDictionary(i => i.Path, StringComparer.OrdinalIgnoreCase);
            }
            catch (JsonException)
            {
            }
        }
        return new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 拍一次快照;没有变化、或变化的文件还在写入(最近 <paramref name="stableFor"/> 内改过)时返回 null。
    /// </summary>
    public async Task<string?> TakeAsync(string reason, TimeSpan stableFor, DateTime utcNow, CancellationToken ct)
    {
        var cur = Scan();
        var last = LastState();
        var changed = cur.Values.Where(i => !last.TryGetValue(i.Path, out var o) || o.Size != i.Size || o.MTimeTicks != i.MTimeTicks).ToList();
        if (changed.Count == 0) return null;
        if (changed.Any(i => utcNow - new DateTime(i.MTimeTicks, DateTimeKind.Utc) < stableFor)) return null;

        var dir = Path.Combine(Root, utcNow.ToLocalTime().ToString("yyyyMMdd-HHmmss"));
        try
        {
            foreach (var item in changed)
            {
                var src = Path.Combine(gameRoot, item.Path.Replace('/', Path.DirectorySeparatorChar));
                var dst = Path.Combine(dir, item.Path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                await using (var s = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, true))
                await using (var d = File.Create(dst))
                    await s.CopyToAsync(d, ct).ConfigureAwait(false);
                File.SetLastWriteTimeUtc(dst, new DateTime(item.MTimeTicks, DateTimeKind.Utc));
                // 拷贝期间被游戏改写了:这次作废,下次再拍
                var after = new FileInfo(src);
                if (after.Length != item.Size || after.LastWriteTimeUtc.Ticks != item.MTimeTicks)
                    throw new IOException("文件在拷贝时被修改");
            }
            var meta = new Meta { CreatedUtc = utcNow, Reason = reason, Files = changed, State = cur.Values.ToList() };
            await File.WriteAllTextAsync(Path.Combine(dir, LocalBackups.MetaFile), JsonSerializer.Serialize(meta), ct).ConfigureAwait(false);
            return dir;
        }
        catch (IOException)
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            return null;
        }
    }
}
