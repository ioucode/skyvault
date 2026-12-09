using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CS2Sync.Core.Model;

/// <summary>
/// 一次同步后云端的完整文件清单。清单一旦上传就不再修改,
/// 最新(按 Id 排序最大)的清单即云端当前状态。
/// </summary>
public sealed class Manifest
{
    /// <summary>
    /// 本版本能读懂的清单格式。以后改了清单结构就把它加一:旧客户端读到更高的格式会拒绝同步,
    /// 而不是按旧含义去理解新清单(那样可能把看不懂的条目当成已删除,进而删本地文件或 GC 掉云端 blob)。
    /// </summary>
    public const int CurrentFormat = 1;

    public int Format { get; set; } = CurrentFormat;
    public string Id { get; set; } = "";
    public string? Parent { get; set; }
    public string DeviceId { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    /// <summary>sync / upload / restore</summary>
    public string Kind { get; set; } = "sync";
    public List<FileEntry> Files { get; set; } = [];

    [JsonIgnore] public long TotalSize => Files.Sum(f => f.Size);

    public Dictionary<string, FileEntry> ToMap() => FileMap.From(Files);

    /// <summary>
    /// 新清单的 Id:取本机时间,但保证排在 <paramref name="parentId"/> 之后。
    /// 否则时钟偏慢的电脑推的新版本会排在旧的最新版前面,永远成不了最新版。
    /// </summary>
    public static string NewIdAfter(DateTime utc, string deviceId, string? parentId)
    {
        if (parentId != null && TryParseTime(parentId, out var parent) && parent >= utc) utc = parent.AddMilliseconds(1);
        return NewId(utc, deviceId);
    }

    /// <summary>从 Id 前缀解析出时间(yyyyMMddTHHmmssfffZ)。</summary>
    public static bool TryParseTime(string id, out DateTime utc)
    {
        var ok = DateTime.TryParseExact(id.Split('_')[0], "yyyyMMdd'T'HHmmssfff'Z'", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out utc);
        return ok;
    }

    public static string NewId(DateTime utc, string deviceId)
    {
        var dev = deviceId.Length >= 8 ? deviceId[..8] : deviceId;
        return $"{utc:yyyyMMdd'T'HHmmssfff'Z'}_{dev}_{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(3))}";
    }

    static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    public void WriteTo(Stream output)
    {
        using var gz = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true);
        JsonSerializer.Serialize(gz, this, Json);
    }

    public static Manifest ReadFrom(Stream input)
    {
        using var gz = new GZipStream(input, CompressionMode.Decompress, leaveOpen: true);
        return JsonSerializer.Deserialize<Manifest>(gz, Json) ?? throw new InvalidDataException("清单为空");
    }

    public void Save(string file)
    {
        var tmp = file + ".tmp";
        using (var fs = File.Create(tmp)) WriteTo(fs);
        File.Move(tmp, file, overwrite: true);
    }

    public static Manifest Load(string file)
    {
        using var fs = File.OpenRead(file);
        return ReadFrom(fs);
    }
}
