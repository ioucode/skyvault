using System.Text.Json;

namespace CS2Sync.Core.Update;

/// <summary>更新版本信息;自建后台或 GitHub Releases 均可产出。</summary>
public sealed record UpdateInfo(Version Version, string Sha256, long Size, string Notes, string? DownloadUrl = null);

/// <summary>GitHub Releases /latest 返回的原始资产元数据。</summary>
public sealed record GitHubReleaseMeta(Version Version, string ExeUrl, long Size, string? Sha256Url, string? DigestSha256, string Notes);

public static class ReleaseFeed
{
    public const string ExeName = "SkyVault.exe";
    public const string Sha256Name = "SkyVault.exe.sha256";
    public const string DefaultGitHubRepo = "ioucode/skyvault";

    public static Version? ParseVersion(string tag)
    {
        var core = tag.Trim().TrimStart('v', 'V').Split('-', '+')[0];
        if (!Version.TryParse(core, out var v)) return null;
        return new Version(v.Major, v.Minor, Math.Max(v.Build, 0));
    }

    public static bool IsValidSha256(string? s) =>
        s is { Length: 64 } && s.All(Uri.IsHexDigit);

    /// <summary>解析 .sha256 文本(形如 "&lt;64位hex&gt;  SkyVault.exe")。</summary>
    public static string ParseSha256File(string content)
    {
        var first = content.Trim().Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        if (!IsValidSha256(first)) throw new InvalidDataException("校验文件 (.sha256) 格式无效");
        return first.ToLowerInvariant();
    }

    /// <summary>解析配置后台 latest 接口;服务器上还没有发布任何版本时返回 null。</summary>
    public static UpdateInfo? ParseLatest(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        if (!r.TryGetProperty("available", out var a) || a.ValueKind != JsonValueKind.True) return null;
        var version = ParseVersion(r.GetProperty("version").GetString() ?? "") ?? throw new InvalidDataException("服务器返回的版本号无法识别");
        var sha = r.GetProperty("sha256").GetString() ?? "";
        if (!IsValidSha256(sha)) throw new InvalidDataException("服务器返回的 SHA-256 格式不对");
        return new UpdateInfo(version, sha.ToLowerInvariant(), r.GetProperty("size").GetInt64(),
            r.TryGetProperty("notes", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "");
    }

    /// <summary>解析 GitHub Releases /releases/latest JSON;草稿、预发布或缺少 exe 资产时返回 null。</summary>
    public static GitHubReleaseMeta? ParseGitHubLatest(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        if (r.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) return null;
        if (r.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True) return null;
        var tag = r.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
        var version = ParseVersion(tag);
        if (version == null) return null;
        if (!r.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;

        string? exeUrl = null, shaUrl = null, digestSha = null;
        long size = 0;
        foreach (var item in assets.EnumerateArray())
        {
            var name = item.TryGetProperty("name", out var nm) && nm.ValueKind == JsonValueKind.String ? nm.GetString() ?? "" : "";
            var url = item.TryGetProperty("browser_download_url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() ?? "" : "";
            if (string.Equals(name, ExeName, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(url))
            {
                exeUrl = url;
                size = item.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number ? sz.GetInt64() : 0;
                if (item.TryGetProperty("digest", out var dg) && dg.ValueKind == JsonValueKind.String)
                {
                    var raw = dg.GetString() ?? "";
                    if (raw.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    {
                        var hex = raw["sha256:".Length..].Trim();
                        if (IsValidSha256(hex)) digestSha = hex.ToLowerInvariant();
                    }
                }
            }
            else if (string.Equals(name, Sha256Name, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(url))
            {
                shaUrl = url;
            }
        }
        if (exeUrl == null || size <= 0 || (shaUrl == null && digestSha == null)) return null;
        var notes = r.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() ?? "" : "";
        return new GitHubReleaseMeta(version, exeUrl, size, shaUrl, digestSha, notes);
    }

    /// <summary>当前版本低于发布版本才算有更新(比较 主.次.修订 三段)。</summary>
    public static bool IsNewer(Version latest, Version current) =>
        new Version(latest.Major, latest.Minor, Math.Max(latest.Build, 0)) >
        new Version(current.Major, current.Minor, Math.Max(current.Build, 0));
}
