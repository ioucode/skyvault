using System.Security.Cryptography;
using System.Text;
using CS2Sync.Core.Model;
using CS2Sync.Core.Scanning;
using CS2Sync.Core.Storage;

namespace CS2Sync.Core.Sync;

public sealed class SyncOptions
{
    public required string GameDataRoot { get; init; }
    public required ScopeFilter Filter { get; init; }
    public required string DeviceId { get; init; }
    public required string DeviceName { get; init; }
    /// <summary>本工具的状态目录(清单缓存、同步基线、备份、哈希缓存)。</summary>
    public required string StateDir { get; init; }
    public int Parallelism { get; init; } = 4;
    public int KeepLocalBackups { get; init; } = 10;
    public Func<bool> IsGameRunning { get; init; } = GameInfo.IsRunning;
    public Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;
}

public sealed class SyncPreview
{
    public required SyncMode Mode { get; init; }
    public required SyncPlan Plan { get; init; }
    public required string? HeadId { get; init; }
    public required Manifest? Head { get; init; }
    /// <summary>本次要对齐的云端状态:通常就是 Head,恢复历史版本时是那个历史清单。</summary>
    public required IReadOnlyDictionary<string, FileEntry> Target { get; init; }
    public required string Kind { get; init; }
    public required int LocalCount { get; init; }
    /// <summary>云端目标里在同步范围内的文件数。</summary>
    public int RemoteCount { get; init; }
    public bool GameRunning { get; init; }

    /// <summary>
    /// 智能同步要删掉一侧大半文件(比如游戏目录被清空、网盘目录被换掉):很可能不是用户本意,
    /// 自动同步遇到这种情况应停下来,手动同步时先确认。
    /// </summary>
    public bool LooksLikeMassDeletion =>
        Mode == SyncMode.Auto && (Massive(Plan.RemoteDeletes.Count, RemoteCount) || Massive(Plan.LocalDeletes.Count, LocalCount));

    static bool Massive(int deletes, int total) => deletes >= 5 && deletes * 2 >= total;

    public string Summary()
    {
        var p = Plan;
        var sb = new StringBuilder();
        sb.Append($"本地 {LocalCount} 个文件；云端最新版本 {(HeadId ?? "（无）")}。");
        if (p.IsEmpty) return sb.Append("已经是同步状态。").ToString();
        sb.Append($"上传 {p.Uploads.Count} 个（{Fmt.Size(p.Uploads.Sum(u => u.Size))}），");
        sb.Append($"下载 {p.Downloads.Count} 个（{Fmt.Size(p.Downloads.Sum(d => d.Size))}），");
        sb.Append($"删除本地 {p.LocalDeletes.Count} 个，云端移除 {p.RemoteDeletes.Count} 个");
        if (p.Conflicts.Count > 0) sb.Append($"，冲突 {p.Conflicts.Count} 个");
        return sb.Append('。').ToString();
    }
}

public sealed record SyncResult(
    int Uploaded, long UploadedBytes, int Downloaded, long DownloadedBytes, int LocalDeleted,
    string? NewManifestId, string? BackupDir)
{
    public string Summary() =>
        $"完成：上传 {Uploaded} 个（{Fmt.Size(UploadedBytes)}），下载 {Downloaded} 个（{Fmt.Size(DownloadedBytes)}），删除本地 {LocalDeleted} 个" +
        (NewManifestId != null ? $"，新版本 {NewManifestId}" : "") +
        (BackupDir != null ? $"。被替换的本地文件已备份到 {BackupDir}" : "");
}

public sealed class GameRunningException() : Exception("天际线2 正在运行，请先退出游戏再同步（游戏运行中存档/mod 文件可能正在写入）。");

public sealed class RemoteChangedException() : Exception("同步过程中云端出现了新版本（另一台设备刚同步过），请重新同步。");

/// <summary>云端清单由更新版本的程序写入,本版本读不懂。重试无用,只能升级。</summary>
public sealed class ManifestFormatTooNewException(string id, int format)
    : Exception($"云端版本 {id} 由更新版本的天际存档箱写入（清单格式 {format}，本程序只支持到 {Manifest.CurrentFormat}），请先升级本程序再同步。")
{
    public string ManifestId { get; } = id;
    public int Format { get; } = format;
}

public sealed class SyncEngine
{
    readonly IRemoteStore _store;
    readonly SyncOptions _opt;
    readonly Action<string> _log;
    readonly IProgress<SyncProgress>? _progress;
    readonly string _targetDir;
    readonly HashCache _hashCache;

    public RemoteRepo Repo { get; }

    public SyncEngine(IRemoteStore store, SyncOptions opt, Action<string>? log = null, IProgress<SyncProgress>? progress = null)
    {
        _store = store;
        _opt = opt;
        _log = log ?? (_ => { });
        _progress = progress;
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(store.Identity)))[..16];
        _targetDir = Path.Combine(opt.StateDir, "targets", key);
        Repo = new RemoteRepo(store, Path.Combine(_targetDir, "manifests"));
        _hashCache = HashCache.Load(Path.Combine(opt.StateDir, "hashcache.json"));
    }

    string StateFile => Path.Combine(_targetDir, "state.json");
    string BackupsRoot => Path.Combine(_opt.StateDir, "backups");

    public SyncState LoadState() => SyncState.Load(StateFile);

    bool InScope(string path) => _opt.Filter.Matches(path);

    string Full(string rel)
    {
        // 清单来自云端,不可信:拒绝 .. 和绝对路径,防止写到游戏目录之外
        if (rel.Length == 0 || rel.StartsWith('/') || rel.Contains(':') ||
            rel.Split('/').Any(s => s is "" or "." or ".."))
            throw new InvalidDataException($"非法路径：{rel}");
        return Path.Combine(_opt.GameDataRoot, rel.Replace('/', Path.DirectorySeparatorChar));
    }

    void EnsureGameNotRunning()
    {
        if (_opt.IsGameRunning()) throw new GameRunningException();
    }

    async Task<Dictionary<string, FileEntry>?> LoadBaseAsync(IReadOnlyCollection<string> remoteIds, string? headId, CancellationToken ct)
    {
        var state = LoadState();
        var baseId = state.BaseManifestId;
        if (baseId == null) return null;
        Dictionary<string, FileEntry> map;
        try
        {
            map = (await Repo.GetManifestAsync(baseId, ct).ConfigureAwait(false)).ToMap();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // 基线清单已被清理掉:退化为首次同步(不会删除任何东西,双边不同的文件算冲突)
            _log($"找不到上次同步的基线版本 {baseId}（{(remoteIds.Contains(baseId) ? "损坏" : "已被清理")}），按首次同步处理。");
            return null;
        }

        if (headId != null && headId != baseId && await MergeBaseAsync(baseId, headId, ct).ConfigureAwait(false) is { } mergeBase &&
            mergeBase != baseId)
        {
            _log($"云端最新版本 {headId} 不是在本机上次同步的版本 {baseId} 之后产生的（两台电脑几乎同时同步过），以共同的上一版 {mergeBase} 为基准合并双方的改动。");
            map = (await Repo.GetManifestAsync(mergeBase, ct).ConfigureAwait(false)).ToMap();
        }

        // 上次同步时不在范围内的文件本机从没同步过,本地没有它们不代表删掉了:从基线里去掉,按首次同步处理
        if (state.Includes is { } includes)
        {
            var then = new ScopeFilter(includes, Scopes.GlobalExcludes);
            foreach (var path in map.Keys.Where(p => !then.Matches(p)).ToList()) map.Remove(path);
        }
        return map;
    }

    const int MaxLineage = 100_000;

    /// <summary>
    /// 基线与云端最新版最近的共同祖先(沿清单的 Parent 往回找)。
    /// 最新版是基线的后代时就是基线本身;链条因旧版本被清理而断开、找不到时返回 null。
    /// </summary>
    async Task<string?> MergeBaseAsync(string baseId, string headId, CancellationToken ct)
    {
        // 常见情况:最新版就是基线的后代,沿最新版往回走就能碰到基线
        var headLine = new HashSet<string>(StringComparer.Ordinal);
        for (string? id = headId; id != null && headLine.Count < MaxLineage && headLine.Add(id);)
        {
            if (id == baseId) return baseId;
            id = (await TryGetManifestAsync(id, ct).ConfigureAwait(false))?.Parent;
        }
        // 分叉:沿基线往回找,第一个也在最新版那条线上的就是共同祖先
        var baseLine = new HashSet<string>(StringComparer.Ordinal);
        for (string? id = baseId; id != null && baseLine.Count < MaxLineage && baseLine.Add(id);)
        {
            if (headLine.Contains(id)) return id;
            id = (await TryGetManifestAsync(id, ct).ConfigureAwait(false))?.Parent;
        }
        return null;
    }

    async Task<Manifest?> TryGetManifestAsync(string id, CancellationToken ct)
    {
        try
        {
            return await Repo.GetManifestAsync(id, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null;
        }
    }

    async Task<Dictionary<string, FileEntry>> ScanAsync(CancellationToken ct)
    {
        if (!Directory.Exists(_opt.GameDataRoot))
            throw new DirectoryNotFoundException($"游戏数据目录不存在：{_opt.GameDataRoot}");
        var local = await LocalScanner.ScanAsync(_opt.GameDataRoot, _opt.Filter, _hashCache, _progress, ct).ConfigureAwait(false);
        _hashCache.Save();
        return local;
    }

    public async Task<SyncPreview> PreviewAsync(SyncMode mode, CancellationToken ct)
    {
        _progress?.Report(new SyncProgress("读取云端版本", 0, 1));
        var ids = await Repo.ListManifestIdsAsync(ct).ConfigureAwait(false);
        var headId = ids.Count > 0 ? ids[^1] : null;
        var head = headId != null ? await Repo.GetManifestAsync(headId, ct).ConfigureAwait(false) : null;
        var headMap = head?.ToMap() ?? FileMap.Create();
        var baseMap = mode == SyncMode.Auto ? await LoadBaseAsync(ids, headId, ct).ConfigureAwait(false) : null;
        var local = await ScanAsync(ct).ConfigureAwait(false);
        var plan = SyncPlanner.Plan(mode, baseMap, local, headMap, InScope);
        return new SyncPreview
        {
            Mode = mode,
            Plan = plan,
            HeadId = headId,
            Head = head,
            Target = headMap,
            Kind = mode == SyncMode.UploadOnly ? "upload" : "sync",
            LocalCount = local.Count,
            RemoteCount = headMap.Keys.Count(InScope),
            GameRunning = _opt.IsGameRunning(),
        };
    }

    /// <summary>把本地恢复成某个历史版本,并把结果作为新版本推到云端(其他设备下次同步也会拿到)。</summary>
    public async Task<SyncPreview> PreviewRestoreAsync(string manifestId, CancellationToken ct)
    {
        var ids = await Repo.ListManifestIdsAsync(ct).ConfigureAwait(false);
        var headId = ids.Count > 0 ? ids[^1] : null;
        var head = headId != null ? await Repo.GetManifestAsync(headId, ct).ConfigureAwait(false) : null;
        var target = (await Repo.GetManifestAsync(manifestId, ct).ConfigureAwait(false)).ToMap();
        var local = await ScanAsync(ct).ConfigureAwait(false);
        var plan = SyncPlanner.Plan(SyncMode.DownloadOnly, null, local, target, InScope);
        return new SyncPreview
        {
            Mode = SyncMode.DownloadOnly,
            Plan = plan,
            HeadId = headId,
            Head = head,
            Target = target,
            Kind = "restore",
            LocalCount = local.Count,
            GameRunning = _opt.IsGameRunning(),
        };
    }

    public async Task<SyncResult> ExecuteAsync(SyncPreview preview, ConflictChoice? choice, CancellationToken ct)
    {
        EnsureGameNotRunning();
        var plan = preview.Plan;
        var now = _opt.UtcNow();
        if (plan.Conflicts.Count > 0)
        {
            if (choice == null) throw new InvalidOperationException("存在冲突，需要先选择处理方式");
            SyncPlanner.ResolveConflicts(plan, choice.Value, _opt.DeviceName, now.ToLocalTime());
        }

        var headMap = preview.Head?.ToMap() ?? FileMap.Create();
        var merged = SyncPlanner.MergedRemote(headMap, preview.Target, InScope, plan);
        var needPush = (preview.Mode != SyncMode.DownloadOnly || preview.Kind == "restore") &&
                       !FileMap.SameContent(merged, headMap);

        var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, _opt.Parallelism), CancellationToken = ct };

        // 0. 预览之后云端又有了新版本:这时还没动过本地和云端,直接让用户重新同步
        if (!plan.IsEmpty || needPush) await EnsureHeadUnchangedAsync(preview, ct).ConfigureAwait(false);

        // 1. 上传云端还没有的 blob。"两者都保留"的本地冲突文件此时还没改名,从原路径读。
        //    只信任最新版引用的 blob:旧版本随时可能被清理,它们引用的文件本体不一定还在。
        long upBytes = 0;
        var upCount = 0;
        if (plan.Uploads.Count > 0)
        {
            var renamedFrom = plan.LocalRenames.ToDictionary(r => r.To, r => r.From, StringComparer.OrdinalIgnoreCase);
            var known = new HashSet<string>(preview.Head?.Files.Select(f => f.Hash) ?? [], StringComparer.OrdinalIgnoreCase);
            var todo = plan.Uploads.Where(u => !known.Contains(u.Hash)).DistinctBy(u => u.Hash, StringComparer.OrdinalIgnoreCase).ToList();
            var total = todo.Sum(u => u.Size);
            await Parallel.ForEachAsync(todo, parallel, async (e, token) =>
            {
                var full = Full(renamedFrom.TryGetValue(e.Path, out var from) ? from : e.Path);
                var fi = new FileInfo(full);
                if (!fi.Exists || fi.Length != e.Size || fi.LastWriteTimeUtc.Ticks != e.MTimeTicks)
                    throw new IOException($"{e.Path} 在扫描后被修改了，请重新同步");
                await _store.UploadFileAsync(RemoteRepo.BlobPath(e.Hash), full, e.Hash, token).ConfigureAwait(false);
                var bytes = Interlocked.Add(ref upBytes, e.Size);
                Interlocked.Increment(ref upCount);
                _progress?.Report(new SyncProgress("上传", bytes, total, e.Path));
            }).ConfigureAwait(false);
            var skipped = plan.Uploads.Count - todo.Count;
            if (skipped > 0) _log($"{skipped} 个文件云端已有相同内容，跳过上传");
        }

        // 2. 先推送新清单,再改本地:云端被抢先时(RemoteChangedException)本地还原封未动。
        //    之后本地步骤若失败,同步基线不会前进,下次同步会从这里接着做完。
        string? newId = null;
        if (needPush)
        {
            await EnsureHeadUnchangedAsync(preview, ct).ConfigureAwait(false);
            var m = new Manifest
            {
                // 编号保证排在当前最新版之后,本机时钟偏慢也能成为最新版
                Id = Manifest.NewIdAfter(now, _opt.DeviceId, preview.HeadId),
                Parent = preview.HeadId,
                DeviceId = _opt.DeviceId,
                DeviceName = _opt.DeviceName,
                CreatedUtc = now,
                Kind = preview.Kind,
                Files = merged.Values.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList(),
            };
            _progress?.Report(new SyncProgress("写入新版本", 0, 1));
            await Repo.PushManifestAsync(m, ct).ConfigureAwait(false);
            newId = m.Id;

            var after = await Repo.ListManifestIdsAsync(ct).ConfigureAwait(false);
            if (after.Count > 0 && after[^1] != newId)
                _log($"⚠ 另一台设备几乎同时推送了版本 {after[^1]}，下次同步会以共同的上一版为基准合并双方的改动。");
        }

        var backup = new BackupSession(BackupsRoot, _opt.GameDataRoot, now.ToLocalTime());
        BackupSession.Prune(BackupsRoot, _opt.KeepLocalBackups);

        // 3. "两者都保留":把本地冲突文件改名
        foreach (var (from, to) in plan.LocalRenames)
        {
            var src = Full(from);
            var dst = Full(to);
            var fi = new FileInfo(src);
            var (size, mtime) = (fi.Length, fi.LastWriteTimeUtc.Ticks);
            File.Move(src, dst);
            var entry = plan.Uploads.First(u => u.Path == to);
            _hashCache.Set(to, size, mtime, entry.Hash);
            _hashCache.Remove(from);
            _log($"冲突：本地版本已改名为 {to}");
        }

        // 4. 下载到本地(先下到临时文件并校验,再把旧文件挪进备份)
        long downBytes = 0;
        var downCount = 0;
        var downTotal = plan.Downloads.Sum(d => d.Size);
        await Parallel.ForEachAsync(plan.Downloads, parallel, async (e, token) =>
        {
            var full = Full(e.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            var tmp = full + ".cs2sync.tmp";
            try
            {
                await using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
                    await _store.DownloadToAsync(RemoteRepo.BlobPath(e.Hash), fs, token).ConfigureAwait(false);
                var h = await Hashing.Sha256FileAsync(tmp, token).ConfigureAwait(false);
                if (!string.Equals(h, e.Hash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"{e.Path} 下载内容校验失败");
                backup.Preserve(e.Path);
                File.Move(tmp, full, overwrite: true);
            }
            finally
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
            File.SetLastWriteTimeUtc(full, e.MTimeUtc);
            _hashCache.Set(e.Path, e.Size, e.MTimeTicks, e.Hash);
            var bytes = Interlocked.Add(ref downBytes, e.Size);
            Interlocked.Increment(ref downCount);
            _progress?.Report(new SyncProgress("下载", bytes, downTotal, e.Path));
        }).ConfigureAwait(false);

        // 5. 删除本地(同样是挪进备份)
        foreach (var rel in plan.LocalDeletes)
        {
            backup.Preserve(rel);
            _hashCache.Remove(rel);
            PruneEmptyDirs(Path.GetDirectoryName(Full(rel))!);
        }
        _hashCache.Save();

        var state = LoadState();
        state.BaseManifestId = newId ?? preview.HeadId;
        state.LastSyncUtc = now;
        state.Includes = _opt.Filter.IncludePatterns.ToList();
        state.Save(StateFile);
        _progress?.Report(new SyncProgress("完成", 1, 1));

        return new SyncResult(upCount, upBytes, downCount, downBytes, plan.LocalDeletes.Count, newId,
            backup.Count > 0 ? backup.Dir : null);
    }

    async Task EnsureHeadUnchangedAsync(SyncPreview preview, CancellationToken ct)
    {
        var latest = await Repo.ListManifestIdsAsync(ct).ConfigureAwait(false);
        if ((latest.Count > 0 ? latest[^1] : null) != preview.HeadId) throw new RemoteChangedException();
    }

        void PruneEmptyDirs(string dir)
    {
        var root = Path.GetFullPath(_opt.GameDataRoot).TrimEnd(Path.DirectorySeparatorChar);
        var cur = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar);
        // 不动顶层目录(Saves、Mods 等),只清理因删除而变空的子目录
        while (cur.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            var depth = Path.GetRelativePath(root, cur).Split(Path.DirectorySeparatorChar).Length;
            if (depth < 2 || !Directory.Exists(cur) || Directory.EnumerateFileSystemEntries(cur).Any()) return;
            Directory.Delete(cur);
            cur = Path.GetDirectoryName(cur)!;
        }
    }
}

public static class Fmt
{
    public static string Size(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double v = bytes;
        var i = 0;
        while (v >= 1024 && i < units.Length - 1)
        {
            v /= 1024;
            i++;
        }
        return i == 0 ? $"{bytes} B" : $"{v:0.##} {units[i]}";
    }
}
