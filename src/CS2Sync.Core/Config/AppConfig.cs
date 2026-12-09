using System.Text.Json;
using System.Text.Json.Serialization;
using CS2Sync.Core.Scanning;
using CS2Sync.Core.Storage;
using CS2Sync.Core.Sync;

namespace CS2Sync.Core.Config;

/// <summary>Cloud = 「云端账号」托管存储(登录即用,数据加密存在服务器提供的对象存储里)。</summary>
public enum BackendKind { SyncFolder, S3, WebDav, Cloud }

public sealed class SyncFolderSettings
{
    /// <summary>网盘客户端的本地同步目录,例如中国移动云盘 PC 版的同步盘文件夹。</summary>
    public string Path { get; set; } = "";
}

/// <summary>配置后台账号。Token 与 DataKey 经 DPAPI 加密落盘。</summary>
public sealed class AccountSettings
{
    /// <summary>cloud = 云账号(配置随账号走,可用托管存储);local = 本地账号(不登录,配置只在本机)。</summary>
    public string Mode { get; set; } = "local";
    public string ServerUrl { get; set; } = "";
    public string Username { get; set; } = "";
    public string Token { get; set; } = "";
    /// <summary>端到端加密的数据密钥(base64),只存在本机。</summary>
    public string DataKey { get; set; } = "";
    /// <summary>本机最后一次与云端对齐的配置版本。</summary>
    public long ProfileVersion { get; set; }
    /// <summary>上次拉到的云端配置原文,推送时以它为底,保留本机不认识的字段。</summary>
    public string LastCloudSettings { get; set; } = "";

    [System.Text.Json.Serialization.JsonIgnore] public bool LoggedIn => Token.Length > 0 && DataKey.Length > 0;
}

public sealed class AppConfig
{
    /// <summary>存档类内容(存档、地图、mod 设置等)的存储方式。</summary>
    public BackendKind Backend { get; set; } = BackendKind.SyncFolder;
    /// <summary>
    /// Mod 文件的存储:same = 跟随存档(存档用云端账号时等同 none);SyncFolder / WebDav / S3;
    /// none = 不同步 mod 文件,只上报 Paradox Mods 订阅清单。托管存储(Cloud)不存 mod。
    /// </summary>
    public string ModStorage { get; set; } = "same";
    /// <summary>云端根目录 / S3 前缀。</summary>
    public string RemoteRoot { get; set; } = "CS2CloudSync";
    public string GameDataPath { get; set; } = GameInfo.DefaultUserDataPath();
    public string DeviceId { get; set; } = Guid.NewGuid().ToString("N");
    public string DeviceName { get; set; } = Environment.MachineName;
    public List<string> EnabledScopes { get; set; } = Scopes.DefaultEnabledIds.ToList();
    /// <summary>额外要同步的 glob(相对游戏数据目录)。</summary>
    public List<string> CustomIncludes { get; set; } = [];
    public int Parallelism { get; set; } = 4;
    public int KeepVersions { get; set; } = 30;
    public bool AutoSyncOnGameExit { get; set; } = true;
    /// <summary>点关闭时缩到托盘继续在后台运行(退出游戏后自动同步依赖程序在运行)。</summary>
    public bool CloseToTray { get; set; } = true;
    public bool AutoStart { get; set; }
    /// <summary>游戏运行中定时给存档拍快照(仅在存档有变化时)。</summary>
    public bool SnapshotsEnabled { get; set; } = true;
    public int SnapshotIntervalMinutes { get; set; } = 10;
    /// <summary>本地备份(同步前备份 + 游戏中快照)每类最多保留份数。</summary>
    public int LocalBackupKeep { get; set; } = 20;
    public int LocalBackupMaxGB { get; set; } = 5;
    public bool AutoCheckUpdate { get; set; } = true;
    /// <summary>system / light / dark</summary>
    public string Theme { get; set; } = "system";
    /// <summary>zh / en,启动时生效。</summary>
    public string Language { get; set; } = "zh";
    public DateTime? LastUpdateCheckUtc { get; set; }

    public SyncFolderSettings SyncFolder { get; set; } = new();
    public S3Settings S3 { get; set; } = new();
    public WebDavSettings WebDav { get; set; } = new();
    public AccountSettings Account { get; set; } = new();

    public static readonly string[] ModScopes = ["mods_pdx", "mods_local"];

    /// <summary>Mod 文件实际使用的存储;null = 不同步 mod 文件。</summary>
    public BackendKind? EffectiveModBackend()
    {
        var kind = ModStorage switch
        {
            "none" => (BackendKind?)null,
            "same" or "" => Backend,
            _ => Enum.TryParse<BackendKind>(ModStorage, out var k) ? k : Backend,
        };
        return kind == BackendKind.Cloud ? null : kind;
    }

    /// <summary>
    /// 按存储方式拆出同步任务:存档与 mod 用同一种存储时合成一个任务(与旧版的云端布局一致),
    /// 否则分成「存档」「Mod」两个任务,各自有独立的版本历史。
    /// </summary>
    public IReadOnlyList<SyncJob> Jobs()
    {
        var mods = EffectiveModBackend();
        var saveScopes = EnabledScopes.Where(s => !ModScopes.Contains(s)).ToList();
        var modScopes = EnabledScopes.Where(s => ModScopes.Contains(s)).ToList();
        if (mods == Backend)
            return [new SyncJob("all", Backend, ScopeFilter.Create(EnabledScopes, CustomIncludes))];
        var jobs = new List<SyncJob> { new("saves", Backend, ScopeFilter.Create(saveScopes, CustomIncludes)) };
        if (mods is { } m && modScopes.Count > 0) jobs.Add(new SyncJob("mods", m, ScopeFilter.Create(modScopes)));
        return jobs;
    }

    /// <summary>存档任务(界面状态、历史版本默认看它)的过滤器。</summary>
    public ScopeFilter CreateFilter() => Jobs()[0].Filter;
}

/// <summary>读写 config.json;密钥字段经 protect/unprotect(Windows 上为 DPAPI)加密落盘。</summary>
public sealed class ConfigStore(string file, Func<string, string> protect, Func<string, string> unprotect)
{
    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public string File => file;

    public AppConfig Load()
    {
        AppConfig cfg;
        try
        {
            cfg = System.IO.File.Exists(file)
                ? JsonSerializer.Deserialize<AppConfig>(System.IO.File.ReadAllText(file), Json) ?? new AppConfig()
                : new AppConfig();
        }
        catch (JsonException)
        {
            System.IO.File.Copy(file, file + ".broken", overwrite: true);
            cfg = new AppConfig();
        }
        cfg.S3.SecretKey = Unprotect(cfg.S3.SecretKey);
        cfg.WebDav.Password = Unprotect(cfg.WebDav.Password);
        cfg.Account.Token = Unprotect(cfg.Account.Token);
        cfg.Account.DataKey = Unprotect(cfg.Account.DataKey);
        if (!System.IO.File.Exists(file)) Save(cfg);
        return cfg;
    }

    public void Save(AppConfig cfg)
    {
        var json = JsonSerializer.Serialize(cfg, Json);
        var copy = JsonSerializer.Deserialize<AppConfig>(json, Json)!;
        copy.S3.SecretKey = Protect(copy.S3.SecretKey);
        copy.WebDav.Password = Protect(copy.WebDav.Password);
        copy.Account.Token = Protect(copy.Account.Token);
        copy.Account.DataKey = Protect(copy.Account.DataKey);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tmp = file + ".tmp";
        System.IO.File.WriteAllText(tmp, JsonSerializer.Serialize(copy, Json));
        System.IO.File.Move(tmp, file, overwrite: true);
    }

    const string Prefix = "enc:";

    string Protect(string s) => string.IsNullOrEmpty(s) ? s : Prefix + protect(s);

    string Unprotect(string s)
    {
        if (string.IsNullOrEmpty(s) || !s.StartsWith(Prefix, StringComparison.Ordinal)) return s;
        try { return unprotect(s[Prefix.Length..]); }
        catch (Exception) { return ""; } // 换了电脑/用户无法解密,需重新填写
    }
}

/// <summary>一个同步任务:把一组同步范围同步到一种存储。</summary>
/// <param name="Name">all / saves / mods</param>
public sealed record SyncJob(string Name, BackendKind Backend, ScopeFilter Filter);

public static class StoreFactory
{
    public static IRemoteStore Create(AppConfig cfg) => Create(cfg, cfg.Backend);

    public static IRemoteStore Create(AppConfig cfg, BackendKind kind) => kind switch
    {
        BackendKind.S3 => new S3Store(cfg.S3, cfg.RemoteRoot),
        BackendKind.WebDav => new WebDavStore(cfg.WebDav, cfg.RemoteRoot),
        BackendKind.Cloud => cfg.Account.LoggedIn
            ? new CloudAccountStore(new Account.AccountClient(cfg.Account.ServerUrl) { Token = cfg.Account.Token },
                Convert.FromBase64String(cfg.Account.DataKey), cfg.Account.Username)
            : throw new ArgumentException("「云端账号」存储需要先登录账号"),
        _ => new SyncFolderStore(cfg.SyncFolder.Path, cfg.RemoteRoot),
    };

    public static SyncEngine CreateEngine(AppConfig cfg, IRemoteStore store, string stateDir,
        Action<string>? log, IProgress<Model.SyncProgress>? progress, ScopeFilter? filter = null) =>
        new(store, new SyncOptions
        {
            GameDataRoot = cfg.GameDataPath,
            Filter = filter ?? cfg.CreateFilter(),
            DeviceId = cfg.DeviceId,
            DeviceName = string.IsNullOrWhiteSpace(cfg.DeviceName) ? Environment.MachineName : cfg.DeviceName,
            StateDir = stateDir,
            Parallelism = cfg.Parallelism,
        }, log, progress);
}
