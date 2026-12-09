using System.Text.Json;

namespace CS2Sync.Core.Sync;

/// <summary>本机针对某个云端目标的同步基线。</summary>
public sealed class SyncState
{
    public string? BaseManifestId { get; set; }
    public DateTime? LastSyncUtc { get; set; }
    /// <summary>
    /// 上次同步时生效的同步范围(glob)。基线里不在这个范围内的文件,本机当时根本没同步过,
    /// 不能拿来判断"本机删掉了"。旧版本的状态文件没有这个字段(null = 按当前范围处理)。
    /// </summary>
    public List<string>? Includes { get; set; }

    public static SyncState Load(string file)
    {
        try
        {
            if (File.Exists(file)) return JsonSerializer.Deserialize<SyncState>(File.ReadAllText(file)) ?? new();
        }
        catch (JsonException)
        {
        }
        return new SyncState();
    }

    public void Save(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this));
        File.Move(tmp, file, overwrite: true);
    }
}
