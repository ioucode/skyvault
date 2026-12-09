using System.Text.Json.Serialization;

namespace CS2Sync.Core.Model;

/// <summary>一个被同步的文件。Path 是相对游戏数据目录、以 '/' 分隔的路径。</summary>
public sealed record FileEntry(string Path, string Hash, long Size, long MTimeTicks)
{
    [JsonIgnore] public DateTime MTimeUtc => new(MTimeTicks, DateTimeKind.Utc);
}

public static class FileMap
{
    public static Dictionary<string, FileEntry> Create() => new(StringComparer.OrdinalIgnoreCase);

    public static Dictionary<string, FileEntry> From(IEnumerable<FileEntry> entries)
    {
        var map = Create();
        foreach (var e in entries) map[e.Path] = e;
        return map;
    }

    public static bool SameContent(IReadOnlyDictionary<string, FileEntry> a, IReadOnlyDictionary<string, FileEntry> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var (path, e) in a)
        {
            if (!b.TryGetValue(path, out var o) || !string.Equals(e.Hash, o.Hash, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }
}
