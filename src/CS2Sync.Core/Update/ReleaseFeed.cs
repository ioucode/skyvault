using System.Text.Json;

namespace CS2Sync.Core.Update;

/// <summary>配置后台 /api/update/latest 返回的版本信息;SHA-256 与大小由服务器在接收发布时自行计算。</summary>
public sealed record UpdateInfo(Version Version, string Sha256, long Size, string Notes);

public static class ReleaseFeed
{
    public const string ExeName = "SkyVault.exe";

    public static Version? ParseVersion(string tag)
    {
        var core = tag.Trim().TrimStart('v', 'V').Split('-', '+')[0];
        if (!Version.TryParse(core, out var v)) return null;
        return new Version(v.Major, v.Minor, Math.Max(v.Build, 0));
    }

    /// <summary>解析 latest 接口;服务器上还没有发布任何版本时返回 null。</summary>
    public static UpdateInfo? ParseLatest(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        if (!r.TryGetProperty("available", out var a) || a.ValueKind != JsonValueKind.True) return null;
        var version = ParseVersion(r.GetProperty("version").GetString() ?? "") ?? throw new InvalidDataException("服务器返回的版本号无法识别");
        var sha = r.GetProperty("sha256").GetString() ?? "";
        if (sha.Length != 64 || !sha.All(Uri.IsHexDigit)) throw new InvalidDataException("服务器返回的 SHA-256 格式不对");
        return new UpdateInfo(version, sha.ToLowerInvariant(), r.GetProperty("size").GetInt64(),
            r.TryGetProperty("notes", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "");
    }

    /// <summary>当前版本低于发布版本才算有更新(比较 主.次.修订 三段)。</summary>
    public static bool IsNewer(Version latest, Version current) =>
        new Version(latest.Major, latest.Minor, Math.Max(latest.Build, 0)) >
        new Version(current.Major, current.Minor, Math.Max(current.Build, 0));
}
