namespace CS2Sync.Core.Scanning;

public sealed record SyncScope(string Id, string Name, string Description, string[] Includes, bool DefaultEnabled);

public static class Scopes
{
    public static readonly IReadOnlyList<SyncScope> All =
    [
        new("saves", "城市存档", "Saves/<账号ID>/*.cok 及 .cid", ["Saves/**"], true),
        new("maps", "地图", "Maps/ 下的自制/导入地图", ["Maps/**"], true),
        new("mods_pdx", "Paradox Mods 订阅", ".cache/Mods 下已下载的订阅 mod 与 playset 元数据（免得另一台机器重新慢慢下载）",
            [".cache/Mods/mods_subscribed/**", ".cache/Mods/playsets_metadata/**"], true),
        new("mods_local", "本地 Mod", "Mods/ 下手动放入的 mod（文件夹名以 . 开头为已禁用）", ["Mods/**"], true),
        new("mods_settings", "Mod 设置与数据", "ModsSettings/ 与 ModsData/", ["ModsSettings/**", "ModsData/**"], true),
        new("game_settings", "游戏设置", "根目录下的 *.coc（含画质/键位等本机相关设置，默认不同步）", ["*.coc"], false),
    ];

    /// <summary>无论启用哪些范围都不同步的文件。</summary>
    public static readonly string[] GlobalExcludes =
    [
        "**/*.cs2sync.tmp",
        "**/*.log",
        "Logs/**",
        "**/Thumbs.db",
        "**/desktop.ini",
    ];

    public static IEnumerable<string> DefaultEnabledIds => All.Where(s => s.DefaultEnabled).Select(s => s.Id);
}

public sealed class ScopeFilter
{
    readonly Glob[] _includes;
    readonly Glob[] _excludes;

    /// <summary>生效的包含规则原文(记进同步状态,下次同步据此判断哪些范围是新开启的)。</summary>
    public IReadOnlyList<string> IncludePatterns { get; }

    public ScopeFilter(IEnumerable<string> includes, IEnumerable<string> excludes)
    {
        IncludePatterns = includes.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim().Replace('\\', '/')).Distinct().ToArray();
        _includes = IncludePatterns.Select(p => new Glob(p)).ToArray();
        _excludes = excludes.Select(p => new Glob(p)).ToArray();
    }

    public static ScopeFilter Create(IEnumerable<string> enabledScopeIds, IEnumerable<string>? customIncludes = null)
    {
        var ids = new HashSet<string>(enabledScopeIds, StringComparer.OrdinalIgnoreCase);
        var includes = Scopes.All.Where(s => ids.Contains(s.Id)).SelectMany(s => s.Includes);
        if (customIncludes != null) includes = includes.Concat(customIncludes);
        return new ScopeFilter(includes, Scopes.GlobalExcludes);
    }

    public bool IsEmpty => _includes.Length == 0;

    public bool Matches(string relPath)
    {
        if (!_includes.Any(g => g.IsMatch(relPath))) return false;
        return !_excludes.Any(g => g.IsMatch(relPath));
    }
}
