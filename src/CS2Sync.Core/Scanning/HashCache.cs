using System.Collections.Concurrent;
using System.Text.Json;

namespace CS2Sync.Core.Scanning;

/// <summary>按 (路径, 大小, 修改时间) 缓存 SHA-256,避免每次都重新哈希几 GB 的 mod。</summary>
public sealed class HashCache
{
    public sealed record Item(long Size, long MTimeTicks, string Hash);

    readonly ConcurrentDictionary<string, Item> _items;
    readonly string? _file;

    HashCache(string? file, IDictionary<string, Item> items)
    {
        _file = file;
        _items = new ConcurrentDictionary<string, Item>(items, StringComparer.OrdinalIgnoreCase);
    }

    public static HashCache InMemory() => new(null, new Dictionary<string, Item>());

    public static HashCache Load(string file)
    {
        try
        {
            if (File.Exists(file))
            {
                var items = JsonSerializer.Deserialize<Dictionary<string, Item>>(File.ReadAllText(file));
                if (items != null) return new HashCache(file, items);
            }
        }
        catch (JsonException)
        {
            // 缓存损坏就当作没有,重新哈希即可
        }
        return new HashCache(file, new Dictionary<string, Item>());
    }

    public string? TryGet(string rel, long size, long mtime) =>
        _items.TryGetValue(rel, out var it) && it.Size == size && it.MTimeTicks == mtime ? it.Hash : null;

    public void Set(string rel, long size, long mtime, string hash) => _items[rel] = new Item(size, mtime, hash);

    public void Remove(string rel) => _items.TryRemove(rel, out _);

    public void Save()
    {
        if (_file == null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        var tmp = _file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new Dictionary<string, Item>(_items)));
        File.Move(tmp, _file, overwrite: true);
    }
}
