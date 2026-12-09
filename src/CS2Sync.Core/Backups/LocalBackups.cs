using System.Globalization;
using CS2Sync.Core.Sync;

namespace CS2Sync.Core.Backups;

public enum BackupKind
{
    /// <summary>同步覆盖/删除本地文件前自动挪出来的旧文件。</summary>
    PreSync,
    /// <summary>游戏运行中定时拍的存档快照。</summary>
    InGame,
}

public sealed record BackupEntry(BackupKind Kind, string Dir, DateTime Time, IReadOnlyList<string> Files, long Size, string? Note);

/// <summary>本地备份(同步前备份 + 游戏中快照)的列举、恢复、删除与容量轮转。</summary>
public static class LocalBackups
{
    public const string MetaFile = "snapshot.json";
    const string DirFormat = "yyyyMMdd-HHmmss";

    public static string BackupsDir(string stateDir) => Path.Combine(stateDir, "backups");
    public static string SnapshotsDir(string stateDir) => Path.Combine(stateDir, "snapshots");

    public static List<BackupEntry> List(string stateDir)
    {
        var list = new List<BackupEntry>();
        Collect(list, BackupsDir(stateDir), BackupKind.PreSync);
        Collect(list, SnapshotsDir(stateDir), BackupKind.InGame);
        return list.OrderByDescending(e => e.Time).ToList();
    }

    static void Collect(List<BackupEntry> list, string root, BackupKind kind)
    {
        if (!Directory.Exists(root)) return;
        foreach (var dir in new DirectoryInfo(root).GetDirectories())
        {
            if (!DateTime.TryParseExact(dir.Name, DirFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var time))
                continue;
            var files = dir.EnumerateFiles("*", SearchOption.AllDirectories)
                .Where(f => !(f.Name == MetaFile && f.DirectoryName == dir.FullName))
                .ToList();
            if (files.Count == 0) continue;
            string? note = null;
            if (kind == BackupKind.InGame && File.Exists(Path.Combine(dir.FullName, MetaFile)))
                note = SnapshotService.ReadReason(Path.Combine(dir.FullName, MetaFile));
            list.Add(new BackupEntry(kind, dir.FullName, time,
                files.Select(f => Path.GetRelativePath(dir.FullName, f.FullName).Replace('\\', '/')).OrderBy(p => p).ToList(),
                files.Sum(f => f.Length), note));
        }
    }

    /// <summary>把备份里的文件放回游戏目录;游戏目录里被替换的当前版本先挪进 <paramref name="safety"/>。</summary>
    public static int Restore(BackupEntry entry, string gameRoot, BackupSession safety)
    {
        var n = 0;
        foreach (var rel in entry.Files)
        {
            var src = Path.Combine(entry.Dir, rel.Replace('/', Path.DirectorySeparatorChar));
            var dst = Path.Combine(gameRoot, rel.Replace('/', Path.DirectorySeparatorChar));
            safety.Preserve(rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(src, dst, overwrite: true);
            File.SetLastWriteTimeUtc(dst, File.GetLastWriteTimeUtc(src));
            n++;
        }
        return n;
    }

    public static void Delete(BackupEntry entry) => Directory.Delete(entry.Dir, recursive: true);

    /// <summary>每类最多保留 keepPerKind 份,且总占用不超过 maxBytes(从最旧的删起,每类至少留最新一份)。</summary>
    public static void EnforceLimits(string stateDir, int keepPerKind, long maxBytes)
    {
        var all = List(stateDir);
        var doomed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in all.GroupBy(e => e.Kind))
            foreach (var e in group.OrderByDescending(e => e.Time).Skip(Math.Max(1, keepPerKind)))
                doomed.Add(e.Dir);

        var remaining = all.Where(e => !doomed.Contains(e.Dir)).OrderBy(e => e.Time).ToList();
        var total = remaining.Sum(e => e.Size);
        var newest = remaining.GroupBy(e => e.Kind).Select(g => g.MaxBy(e => e.Time)!.Dir).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var e in remaining)
        {
            if (total <= maxBytes) break;
            if (newest.Contains(e.Dir)) continue;
            doomed.Add(e.Dir);
            total -= e.Size;
        }
        foreach (var dir in doomed)
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
