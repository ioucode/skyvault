using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CS2Sync.Core.Config;

namespace CS2Sync.Core.Account;

/// <summary>
/// 本机配置 ⇄ 云端配置的映射。三类字段:
///   共享偏好(明文,网页可改) / 凭据(端到端加密) / 本机相关(游戏目录、同步盘路径、设备名等,永不上传)。
/// 字段名与网页端 server/web/app.js 保持一致。
/// </summary>
public static class SharedSettings
{
    /// <summary>把本机的共享偏好叠加到 <paramref name="baseline"/>(上次拉到的云端对象)上,保留本机不认识的字段。</summary>
    public static JsonObject ToCloud(AppConfig c, JsonObject? baseline = null)
    {
        var o = baseline?.DeepClone().AsObject() ?? new JsonObject();
        o["backend"] = c.Backend.ToString();
        o["modStorage"] = c.ModStorage;
        // 多数电脑的网盘同步目录是同一个路径,随账号同步;应用时本机不存在该路径就保留本机设置
        o["syncFolder"] = new JsonObject { ["path"] = c.SyncFolder.Path };
        o["remoteRoot"] = c.RemoteRoot;
        o["webdav"] = new JsonObject { ["url"] = c.WebDav.Url, ["username"] = c.WebDav.Username };
        o["s3"] = new JsonObject
        {
            ["endpoint"] = c.S3.Endpoint, ["region"] = c.S3.Region, ["bucket"] = c.S3.Bucket, ["forcePathStyle"] = c.S3.ForcePathStyle,
        };
        o["enabledScopes"] = new JsonArray(c.EnabledScopes.Select(s => (JsonNode)s).ToArray());
        o["customIncludes"] = new JsonArray(c.CustomIncludes.Select(s => (JsonNode)s).ToArray());
        o["autoSyncOnGameExit"] = c.AutoSyncOnGameExit;
        o["closeToTray"] = c.CloseToTray;
        o["snapshotsEnabled"] = c.SnapshotsEnabled;
        o["snapshotIntervalMinutes"] = c.SnapshotIntervalMinutes;
        o["parallelism"] = c.Parallelism;
        o["keepVersions"] = c.KeepVersions;
        o["localBackupKeep"] = c.LocalBackupKeep;
        o["localBackupMaxGB"] = c.LocalBackupMaxGB;
        o["autoCheckUpdate"] = c.AutoCheckUpdate;
        o["theme"] = c.Theme;
        o["language"] = c.Language;
        return o;
    }

    /// <summary>把云端偏好写进本机配置;缺失或类型不对的字段保持本机原值。</summary>
    public static void Apply(JsonObject o, AppConfig c)
    {
        if (Str(o, "backend") is { } b && Enum.TryParse<BackendKind>(b, out var kind)) c.Backend = kind;
        if (Str(o, "modStorage") is "same" or "none" or "SyncFolder" or "WebDav" or "S3") c.ModStorage = Str(o, "modStorage")!;
        if (Str(o, "remoteRoot") is { Length: > 0 } root) c.RemoteRoot = root;
        if (o["syncFolder"] is JsonObject sf && Str(sf, "path") is { Length: > 0 } path &&
            (c.SyncFolder.Path.Length == 0 || PathExists(path)))
            c.SyncFolder.Path = path;
        if (o["webdav"] is JsonObject w)
        {
            c.WebDav.Url = Str(w, "url") ?? c.WebDav.Url;
            c.WebDav.Username = Str(w, "username") ?? c.WebDav.Username;
        }
        if (o["s3"] is JsonObject s)
        {
            c.S3.Endpoint = Str(s, "endpoint") ?? c.S3.Endpoint;
            c.S3.Region = Str(s, "region") ?? c.S3.Region;
            c.S3.Bucket = Str(s, "bucket") ?? c.S3.Bucket;
            c.S3.ForcePathStyle = Bool(s, "forcePathStyle") ?? c.S3.ForcePathStyle;
        }
        if (Strings(o, "enabledScopes") is { } scopes) c.EnabledScopes = scopes;
        if (Strings(o, "customIncludes") is { } inc) c.CustomIncludes = inc;
        c.AutoSyncOnGameExit = Bool(o, "autoSyncOnGameExit") ?? c.AutoSyncOnGameExit;
        c.CloseToTray = Bool(o, "closeToTray") ?? c.CloseToTray;
        c.SnapshotsEnabled = Bool(o, "snapshotsEnabled") ?? c.SnapshotsEnabled;
        c.SnapshotIntervalMinutes = Int(o, "snapshotIntervalMinutes", 5, 120) ?? c.SnapshotIntervalMinutes;
        c.Parallelism = Int(o, "parallelism", 1, 16) ?? c.Parallelism;
        c.KeepVersions = Int(o, "keepVersions", 1, 9999) ?? c.KeepVersions;
        c.LocalBackupKeep = Int(o, "localBackupKeep", 1, 200) ?? c.LocalBackupKeep;
        c.LocalBackupMaxGB = Int(o, "localBackupMaxGB", 1, 500) ?? c.LocalBackupMaxGB;
        c.AutoCheckUpdate = Bool(o, "autoCheckUpdate") ?? c.AutoCheckUpdate;
        if (Str(o, "theme") is "system" or "light" or "dark") c.Theme = Str(o, "theme")!;
        if (Str(o, "language") is "zh" or "en") c.Language = Str(o, "language")!;
    }

    public sealed class Secrets
    {
        public string WebdavPassword { get; set; } = "";
        public string S3AccessKey { get; set; } = "";
        public string S3SecretKey { get; set; } = "";
    }

    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static string SealSecrets(AppConfig c, byte[] dataKey) =>
        CloudCrypto.Seal(dataKey, JsonSerializer.SerializeToUtf8Bytes(new Secrets
        {
            WebdavPassword = c.WebDav.Password, S3AccessKey = c.S3.AccessKey, S3SecretKey = c.S3.SecretKey,
        }, Json), CloudCrypto.AadSecrets);

    /// <summary>解密并写入凭据;云端没有凭据时不动本机。</summary>
    public static void ApplySecrets(string blob, byte[] dataKey, AppConfig c)
    {
        if (string.IsNullOrEmpty(blob)) return;
        var s = JsonSerializer.Deserialize<Secrets>(CloudCrypto.Open(dataKey, blob, CloudCrypto.AadSecrets), Json) ?? new Secrets();
        c.WebDav.Password = s.WebdavPassword;
        c.S3.AccessKey = s.S3AccessKey;
        c.S3.SecretKey = s.S3SecretKey;
    }

    /// <summary>可替换,便于在非 Windows 的测试环境里模拟"路径存在"。</summary>
    public static Func<string, bool> PathExists { get; set; } = Directory.Exists;

    static string? Str(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static bool? Bool(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    static int? Int(JsonObject o, string k, int min, int max) =>
        o[k] is JsonValue v && v.TryGetValue<int>(out var n) && n >= min && n <= max ? n : null;

    static List<string>? Strings(JsonObject o, string k) =>
        o[k] is JsonArray a ? a.OfType<JsonValue>().Select(x => x.TryGetValue<string>(out var s) ? s : null).OfType<string>().ToList() : null;
}
