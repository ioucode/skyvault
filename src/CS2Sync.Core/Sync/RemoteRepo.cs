using System.Security.Cryptography;
using CS2Sync.Core.Model;
using CS2Sync.Core.Storage;

namespace CS2Sync.Core.Sync;

/// <summary>
/// 云端布局:
///   manifests/&lt;id&gt;.json.gz  每次同步生成的不可变清单,id 按时间排序,最大者为最新
///   blobs/&lt;前2位&gt;/&lt;sha256&gt;   按内容寻址的文件本体(同内容只存一份)
/// </summary>
public sealed class RemoteRepo(IRemoteStore store, string cacheDir)
{
    public const string ManifestDir = "manifests";
    public const string BlobDir = "blobs";
    const string Ext = ".json.gz";

    public IRemoteStore Store => store;

    public static string BlobPath(string hash) => $"{BlobDir}/{hash[..2]}/{hash}";

    public async Task<List<string>> ListManifestIdsAsync(CancellationToken ct)
    {
        var files = await store.ListFilesAsync(ManifestDir, ct).ConfigureAwait(false);
        return files.Where(f => f.Name.EndsWith(Ext, StringComparison.Ordinal))
            .Select(f => f.Name[..^Ext.Length])
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    string CacheFile(string id) => Path.Combine(cacheDir, id + Ext);

    public async Task<Manifest> GetManifestAsync(string id, CancellationToken ct)
    {
        var file = CacheFile(id);
        if (!File.Exists(file))
        {
            Directory.CreateDirectory(cacheDir);
            var tmp = file + ".cs2sync.tmp";
            await using (var fs = File.Create(tmp))
                await store.DownloadToAsync($"{ManifestDir}/{id}{Ext}", fs, ct).ConfigureAwait(false);
            File.Move(tmp, file, overwrite: true);
        }
        var m = Manifest.Load(file);
        if (m.Id != id) throw new InvalidDataException($"清单 {id} 内容与文件名不符");
        // 所有读清单的路径(同步、历史、恢复、完整性检查、GC)都经过这里
        if (m.Format > Manifest.CurrentFormat) throw new ManifestFormatTooNewException(id, m.Format);
        return m;
    }

    public async Task<(string? Id, Manifest? Manifest)> GetHeadAsync(CancellationToken ct)
    {
        var ids = await ListManifestIdsAsync(ct).ConfigureAwait(false);
        if (ids.Count == 0) return (null, null);
        var id = ids[^1];
        return (id, await GetManifestAsync(id, ct).ConfigureAwait(false));
    }

    /// <summary>所有现存清单引用到的 blob;blob 总是先于引用它的清单上传,因此它们都确实存在。</summary>
    public async Task<HashSet<string>> KnownBlobsAsync(IEnumerable<string> ids, CancellationToken ct)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in ids)
        {
            var m = await GetManifestAsync(id, ct).ConfigureAwait(false);
            foreach (var f in m.Files) set.Add(f.Hash);
        }
        return set;
    }

    public async Task PushManifestAsync(Manifest m, CancellationToken ct)
    {
        Directory.CreateDirectory(cacheDir);
        var file = CacheFile(m.Id);
        m.Save(file);
        string sha;
        await using (var fs = File.OpenRead(file))
            sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false));
        await store.UploadFileAsync($"{ManifestDir}/{m.Id}{Ext}", file, sha, ct).ConfigureAwait(false);
    }

    public sealed record VerifyResult(int Versions, int Blobs, int Missing, int SizeMismatch, List<string> AffectedVersions);

    /// <summary>检查所有版本引用的文件本体是否都在云端且大小一致。同步盘模式下"缺失"通常是网盘客户端还没传完。</summary>
    public async Task<VerifyResult> VerifyAsync(Action<string>? log, CancellationToken ct)
    {
        var ids = await ListManifestIdsAsync(ct).ConfigureAwait(false);
        var present = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < 256; i++)
        {
            var shard = i.ToString("x2");
            foreach (var f in await store.ListFilesAsync($"{BlobDir}/{shard}", ct).ConfigureAwait(false))
                present[f.Name] = f.Size;
            if (i % 32 == 31) log?.Invoke($"已检查 {i + 1} / 256 个目录");
        }
        var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mismatch = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var affected = new List<string>();
        var blobs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in ids)
        {
            var m = await GetManifestAsync(id, ct).ConfigureAwait(false);
            var bad = false;
            foreach (var f in m.Files)
            {
                blobs.Add(f.Hash);
                if (!present.TryGetValue(f.Hash, out var size)) { missing.Add(f.Hash); bad = true; }
                else if (size != f.Size) { mismatch.Add(f.Hash); bad = true; }
            }
            if (bad) affected.Add(id);
        }
        return new VerifyResult(ids.Count, blobs.Count, missing.Count, mismatch.Count, affected);
    }

    public sealed record GcResult(int ManifestsDeleted, int BlobsDeleted, int BlobsKeptRecent = 0);

    /// <summary>未被引用的 blob 至少放这么久才删:另一台电脑可能刚传完文件本体、清单还没推上来(同步盘还要等网盘传输)。</summary>
    public static readonly TimeSpan DefaultBlobGrace = TimeSpan.FromHours(24);

    /// <summary>只保留最新 keep 个清单,并删除不再被引用、且上传已超过 <paramref name="grace"/> 的 blob。</summary>
    public async Task<GcResult> GcAsync(int keep, Action<string>? log, CancellationToken ct, TimeSpan? grace = null, DateTime? utcNow = null)
    {
        keep = Math.Max(keep, 1);
        var cutoff = (utcNow ?? DateTime.UtcNow) - (grace ?? DefaultBlobGrace);
        var ids = await ListManifestIdsAsync(ct).ConfigureAwait(false);
        if (ids.Count == 0) return new GcResult(0, 0);
        var drop = ids.Take(Math.Max(0, ids.Count - keep)).ToList();
        var retained = ids.Skip(drop.Count).ToList();
        var referenced = await KnownBlobsAsync(retained, ct).ConfigureAwait(false);

        foreach (var id in drop)
        {
            await store.DeleteAsync($"{ManifestDir}/{id}{Ext}", ct).ConfigureAwait(false);
            var cached = CacheFile(id);
            if (File.Exists(cached)) File.Delete(cached);
        }

        var blobsDeleted = 0;
        var keptRecent = 0;
        for (var i = 0; i < 256; i++)
        {
            var shard = i.ToString("x2");
            var files = await store.ListFilesAsync($"{BlobDir}/{shard}", ct).ConfigureAwait(false);
            foreach (var f in files)
            {
                if (referenced.Contains(f.Name)) continue;
                // 时间未知(存储不提供)时同样保守地保留
                if (f.Modified is not { } modified || modified > cutoff)
                {
                    keptRecent++;
                    continue;
                }
                await store.DeleteAsync($"{BlobDir}/{shard}/{f.Name}", ct).ConfigureAwait(false);
                blobsDeleted++;
            }
            log?.Invoke($"清理 blobs/{shard} 完成（累计删除 {blobsDeleted}）");
        }
        if (keptRecent > 0) log?.Invoke($"{keptRecent} 个未引用的文件是最近上传的（可能属于正在进行的同步），暂不删除");
        return new GcResult(drop.Count, blobsDeleted, keptRecent);
    }
}
