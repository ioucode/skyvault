using System.Text.RegularExpressions;

namespace CS2Sync.Core.Account;

public sealed record SubscribedMod(string Id, string Version)
{
    /// <summary>官方 Paradox Mods 页面。</summary>
    public string Url => $"https://mods.paradoxplaza.com/mods/{Id}/Windows";
}

/// <summary>从 .cache/Mods/mods_subscribed/&lt;id&gt;_&lt;版本&gt; 读出订阅清单(只读目录名,不碰 mod 文件)。</summary>
public static partial class ModScanner
{
    [GeneratedRegex(@"^(\d{1,12})_(\d{1,12})$")]
    private static partial Regex FolderPattern();

    public static List<SubscribedMod> Scan(string gameRoot)
    {
        var dir = Path.Combine(gameRoot, ".cache", "Mods", "mods_subscribed");
        if (!Directory.Exists(dir)) return [];
        return new DirectoryInfo(dir).GetDirectories()
            .Select(d => FolderPattern().Match(d.Name))
            .Where(m => m.Success)
            .Select(m => new SubscribedMod(m.Groups[1].Value, m.Groups[2].Value))
            .OrderBy(m => long.Parse(m.Id))
            .ToList();
    }
}
