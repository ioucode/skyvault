using CS2Sync.Core.Model;

namespace CS2Sync.Core.Sync;

public enum SyncMode
{
    /// <summary>三方比对:只把单边的变化同步到另一边,双边都改了就是冲突。</summary>
    Auto,
    /// <summary>以本地为准覆盖云端。</summary>
    UploadOnly,
    /// <summary>以云端为准覆盖本地。</summary>
    DownloadOnly,
}

public enum ConflictChoice { KeepLocal, KeepRemote, KeepBoth }

public sealed record Conflict(string Path, FileEntry? Base, FileEntry? Local, FileEntry? Remote);

public sealed class SyncPlan
{
    /// <summary>需要写入云端清单的本地文件(新增或修改)。</summary>
    public List<FileEntry> Uploads { get; } = [];
    /// <summary>需要写到本地的云端文件。</summary>
    public List<FileEntry> Downloads { get; } = [];
    public List<string> LocalDeletes { get; } = [];
    public List<string> RemoteDeletes { get; } = [];
    public List<Conflict> Conflicts { get; } = [];
    /// <summary>"两者都保留"时把本地冲突文件改名。</summary>
    public List<(string From, string To)> LocalRenames { get; } = [];
    public int Unchanged { get; set; }

    public bool IsEmpty => Uploads.Count == 0 && Downloads.Count == 0 && LocalDeletes.Count == 0 &&
                           RemoteDeletes.Count == 0 && Conflicts.Count == 0 && LocalRenames.Count == 0;
}

public static class SyncPlanner
{
    public static bool Same(FileEntry? a, FileEntry? b) =>
        a is null ? b is null : b is not null && string.Equals(a.Hash, b.Hash, StringComparison.OrdinalIgnoreCase);

    /// <param name="baseMap">上次同步完成时的状态;首次同步为 null。</param>
    /// <param name="local">本地扫描结果(已按范围过滤)。</param>
    /// <param name="remote">云端目标状态(未过滤,范围外的条目会被忽略)。</param>
    public static SyncPlan Plan(
        SyncMode mode,
        IReadOnlyDictionary<string, FileEntry>? baseMap,
        IReadOnlyDictionary<string, FileEntry> local,
        IReadOnlyDictionary<string, FileEntry> remote,
        Func<string, bool> inScope)
    {
        var plan = new SyncPlan();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in local.Keys) if (inScope(k)) paths.Add(k);
        foreach (var k in remote.Keys) if (inScope(k)) paths.Add(k);
        if (baseMap != null) foreach (var k in baseMap.Keys) if (inScope(k)) paths.Add(k);

        foreach (var p in paths.Order(StringComparer.OrdinalIgnoreCase))
        {
            local.TryGetValue(p, out var l);
            remote.TryGetValue(p, out var r);
            FileEntry? b = null;
            baseMap?.TryGetValue(p, out b);

            if (Same(l, r))
            {
                if (l != null) plan.Unchanged++;
                continue;
            }
            switch (mode)
            {
                case SyncMode.UploadOnly:
                    TakeLocal(plan, p, l);
                    break;
                case SyncMode.DownloadOnly:
                    TakeRemote(plan, p, r);
                    break;
                default:
                    if (Same(l, b)) TakeRemote(plan, p, r);
                    else if (Same(r, b)) TakeLocal(plan, p, l);
                    else plan.Conflicts.Add(new Conflict(p, b, l, r));
                    break;
            }
        }
        return plan;
    }

    static void TakeLocal(SyncPlan plan, string path, FileEntry? l)
    {
        if (l != null) plan.Uploads.Add(l);
        else plan.RemoteDeletes.Add(path);
    }

    static void TakeRemote(SyncPlan plan, string path, FileEntry? r)
    {
        if (r != null) plan.Downloads.Add(r);
        else plan.LocalDeletes.Add(path);
    }

    public static void ResolveConflicts(SyncPlan plan, ConflictChoice choice, string deviceName, DateTime now)
    {
        foreach (var c in plan.Conflicts)
        {
            switch (choice)
            {
                case ConflictChoice.KeepLocal:
                    TakeLocal(plan, c.Path, c.Local);
                    break;
                case ConflictChoice.KeepRemote:
                    TakeRemote(plan, c.Path, c.Remote);
                    break;
                default:
                    if (c.Local == null) plan.Downloads.Add(c.Remote!);
                    else if (c.Remote == null) plan.Uploads.Add(c.Local);
                    else
                    {
                        var renamed = ConflictName(c.Path, deviceName, now);
                        plan.LocalRenames.Add((c.Path, renamed));
                        plan.Uploads.Add(c.Local with { Path = renamed });
                        plan.Downloads.Add(c.Remote);
                    }
                    break;
            }
        }
        plan.Conflicts.Clear();
    }

    /// <summary>City.cok -> City (冲突 PC-1 20260928-1030).cok;.cok.cid 这类双扩展名整体保留。</summary>
    public static string ConflictName(string path, string deviceName, DateTime now)
    {
        var slash = path.LastIndexOf('/');
        var dir = slash < 0 ? "" : path[..(slash + 1)];
        var name = path[(slash + 1)..];
        string ext;
        if (name.EndsWith(".cok.cid", StringComparison.OrdinalIgnoreCase)) ext = name[^8..];
        else
        {
            var dot = name.LastIndexOf('.');
            ext = dot > 0 ? name[dot..] : "";
        }
        var stem = name[..^ext.Length];
        var safeDevice = new string(deviceName.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_').ToArray());
        return $"{dir}{stem} (冲突 {safeDevice} {now:yyyyMMdd-HHmmss}){ext}";
    }

    /// <summary>
    /// 计算同步后云端应有的完整清单:范围外保持云端现状,范围内以 target 为底再叠加本次变更。
    /// </summary>
    public static Dictionary<string, FileEntry> MergedRemote(
        IReadOnlyDictionary<string, FileEntry> head,
        IReadOnlyDictionary<string, FileEntry> target,
        Func<string, bool> inScope,
        SyncPlan plan)
    {
        var m = FileMap.Create();
        foreach (var e in head.Values) if (!inScope(e.Path)) m[e.Path] = e;
        foreach (var e in target.Values) if (inScope(e.Path)) m[e.Path] = e;
        foreach (var p in plan.RemoteDeletes) m.Remove(p);
        foreach (var u in plan.Uploads) m[u.Path] = u;
        return m;
    }
}
