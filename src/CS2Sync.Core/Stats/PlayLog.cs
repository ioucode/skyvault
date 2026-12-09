using System.Text.Json;

namespace CS2Sync.Core.Stats;

/// <summary>一次游戏会话。Key = 游戏进程号 + 启动时间,用来在托盘实例与 Steam 启动项实例之间去重。</summary>
public sealed record PlaySession(string Key, DateTime StartUtc, DateTime EndUtc)
{
    public TimeSpan Duration => EndUtc - StartUtc;
}

public sealed class OpenPlaySession
{
    public string Key { get; set; } = "";
    public DateTime StartUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
}

public sealed class PlayLogData
{
    public List<PlaySession> Sessions { get; set; } = [];
    public OpenPlaySession? Open { get; set; }
    /// <summary>超出保留条数被丢弃的旧会话,只累计总数与总时长。</summary>
    public long ArchivedSeconds { get; set; }
    public int ArchivedCount { get; set; }
}

public sealed record PlaySummary(TimeSpan Today, TimeSpan Last7Days, TimeSpan Total, int Count, PlaySession? Last);

/// <summary>
/// 本机游玩时长记录(%LOCALAPPDATA%\CS2CloudSync\playtime.json)。
/// 托盘实例与 Steam 启动项实例可能同时看到同一局游戏,所以每次读改写都独占文件,并按 Key 去重。
/// 程序在游戏运行中被关掉(关机、崩溃)时,下次启动按最后一次看到游戏的时间补记。
/// </summary>
public sealed class PlayLog(string file)
{
    /// <summary>短于它的会话不记(启动即崩溃、启动器空转等)。</summary>
    public static readonly TimeSpan MinSession = TimeSpan.FromMinutes(1);
    public const int MaxSessions = 2000;

    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public string File => file;

    public static string KeyFor(int pid, DateTime? startUtc) =>
        startUtc is { } s ? $"{pid}@{s.Ticks}" : pid.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>检测到游戏在运行:没有进行中的会话就开一个;同一局重复调用只刷新最后看到的时间。</summary>
    public void Seen(string key, DateTime startUtc, DateTime nowUtc) => Update(d =>
    {
        if (d.Open is { } open && open.Key != key) Close(d, open, open.LastSeenUtc);
        if (d.Open == null)
        {
            if (d.Sessions.Any(s => s.Key == key)) return; // 另一个实例已经记完了这一局
            d.Open = new OpenPlaySession { Key = key, StartUtc = startUtc, LastSeenUtc = nowUtc };
        }
        else d.Open.LastSeenUtc = nowUtc;
    });

    /// <summary>确认游戏已退出:结束这一局。另一个实例已记过同一局时什么都不做。</summary>
    public void Ended(string key, DateTime endUtc) => Update(d =>
    {
        if (d.Open is { } open && open.Key == key) Close(d, open, endUtc);
    });

    /// <summary>启动时调用:游戏没在运行而记录里还有进行中的会话,说明上次没来得及收尾。</summary>
    public void RecoverStale(bool gameRunning) => Update(d =>
    {
        if (!gameRunning && d.Open is { } open) Close(d, open, open.LastSeenUtc);
    });

    static void Close(PlayLogData d, OpenPlaySession open, DateTime endUtc)
    {
        d.Open = null;
        if (endUtc - open.StartUtc < MinSession || d.Sessions.Any(s => s.Key == open.Key)) return;
        d.Sessions.Add(new PlaySession(open.Key, open.StartUtc, endUtc));
        d.Sessions.Sort((a, b) => a.StartUtc.CompareTo(b.StartUtc));
        while (d.Sessions.Count > MaxSessions)
        {
            d.ArchivedSeconds += (long)d.Sessions[0].Duration.TotalSeconds;
            d.ArchivedCount++;
            d.Sessions.RemoveAt(0);
        }
    }

    public PlayLogData Load()
    {
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return Read(fs);
        }
        catch (FileNotFoundException) { return new PlayLogData(); }
        catch (DirectoryNotFoundException) { return new PlayLogData(); }
        catch (IOException) { return new PlayLogData(); } // 另一个实例正在写,摘要稍后再刷新
    }

    /// <summary>今天 / 近 7 天(按本地日期,含今天)/ 累计;进行中的一局算到最后看到的时间。</summary>
    public static PlaySummary Summarize(PlayLogData d, DateTime nowLocal)
    {
        var all = d.Sessions.ToList();
        if (d.Open is { } open && open.LastSeenUtc > open.StartUtc)
            all.Add(new PlaySession(open.Key, open.StartUtc, open.LastSeenUtc));
        var today = nowLocal.Date;
        var weekStart = today.AddDays(-6);
        TimeSpan Within(DateTime from) => all.Aggregate(TimeSpan.Zero, (sum, s) => sum + Overlap(s, from, today.AddDays(1)));
        var total = all.Aggregate(TimeSpan.FromSeconds(d.ArchivedSeconds), (sum, s) => sum + s.Duration);
        return new PlaySummary(Within(today), Within(weekStart), total, d.ArchivedCount + all.Count, all.MaxBy(s => s.StartUtc));
    }

    /// <summary>会话落在本地时间 [from, to) 内的部分(跨午夜的一局按天拆开算)。</summary>
    static TimeSpan Overlap(PlaySession s, DateTime fromLocal, DateTime toLocal)
    {
        var start = s.StartUtc.ToLocalTime();
        var end = s.EndUtc.ToLocalTime();
        if (start < fromLocal) start = fromLocal;
        if (end > toLocal) end = toLocal;
        return end > start ? end - start : TimeSpan.Zero;
    }

    void Update(Action<PlayLogData> change)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var fs = new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                var d = fs.Length == 0 ? new PlayLogData() : Read(fs);
                change(d);
                fs.SetLength(0);
                fs.Position = 0;
                JsonSerializer.Serialize(fs, d, Json);
                return;
            }
            catch (IOException) when (attempt < 20)
            {
                Thread.Sleep(50); // 另一个实例正持有文件,很快就会释放
            }
        }
    }

    static PlayLogData Read(Stream fs)
    {
        try
        {
            return JsonSerializer.Deserialize<PlayLogData>(fs, Json) ?? new PlayLogData();
        }
        catch (JsonException)
        {
            return new PlayLogData(); // 文件损坏就从头记,统计数据不值得让程序报错
        }
    }
}
