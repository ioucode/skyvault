namespace CS2Sync.Core.Backups;

/// <summary>把外部的 .cok 存档(连同同名 .cok.cid)导入到本机的 Saves/&lt;账号ID&gt;/ 下。</summary>
public static class SaveImporter
{
    /// <summary>挑存档目录:Saves 下最近写过存档的那个账号子目录。</summary>
    public static string? FindSaveFolder(string gameRoot)
    {
        var saves = Path.Combine(gameRoot, "Saves");
        if (!Directory.Exists(saves)) return null;
        return new DirectoryInfo(saves).GetDirectories()
            .Select(d => (Dir: d, Latest: d.EnumerateFiles("*.cok").Select(f => f.LastWriteTimeUtc).DefaultIfEmpty(d.LastWriteTimeUtc).Max()))
            .OrderByDescending(x => x.Latest)
            .Select(x => x.Dir.FullName)
            .FirstOrDefault();
    }

    public sealed record Imported(string Source, string Target);

    public static List<Imported> Import(string gameRoot, IEnumerable<string> sourceFiles, DateTime now)
    {
        var folder = FindSaveFolder(gameRoot)
                     ?? throw new DirectoryNotFoundException("没找到存档目录（Saves/<账号ID>）。请先在游戏里保存一次城市再导入。");
        var result = new List<Imported>();
        foreach (var src in sourceFiles)
        {
            if (!src.EndsWith(".cok", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"只能导入 .cok 存档：{Path.GetFileName(src)}");
            var name = Path.GetFileNameWithoutExtension(src);
            var target = Path.Combine(folder, name + ".cok");
            if (File.Exists(target)) target = Path.Combine(folder, $"{name} (导入 {now:yyyyMMdd-HHmm}).cok");
            File.Copy(src, target);
            result.Add(new Imported(src, target));
            if (File.Exists(src + ".cid")) File.Copy(src + ".cid", target + ".cid", overwrite: true);
        }
        return result;
    }
}
