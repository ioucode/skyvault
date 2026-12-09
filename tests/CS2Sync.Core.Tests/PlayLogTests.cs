using CS2Sync.Core.Stats;

namespace CS2Sync.Core.Tests;

public sealed class PlayLogTests : IDisposable
{
    readonly string _tmp = Path.Combine(Path.GetTempPath(), "cs2sync-play-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_tmp, recursive: true); }
        catch (IOException) { }
    }

    PlayLog NewLog() => new(Path.Combine(_tmp, "playtime.json"));

    static readonly DateTime T0 = new(2026, 9, 30, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void RecordsOneSessionFromStartToEnd()
    {
        var log = NewLog();
        var key = PlayLog.KeyFor(100, T0);
        log.Seen(key, T0, T0.AddMinutes(1));
        log.Seen(key, T0, T0.AddMinutes(30));
        log.Ended(key, T0.AddMinutes(45));

        var d = log.Load();
        Assert.Null(d.Open);
        var s = Assert.Single(d.Sessions);
        Assert.Equal(TimeSpan.FromMinutes(45), s.Duration);
    }

    [Fact]
    public void TwoInstancesWatchingTheSameGameRecordItOnce()
    {
        // 托盘实例与 Steam 启动项实例是两个进程,各自一个 PlayLog 对象,共用同一个文件
        var tray = NewLog();
        var steam = NewLog();
        var key = PlayLog.KeyFor(100, T0);
        tray.Seen(key, T0, T0.AddMinutes(1));
        steam.Seen(key, T0, T0.AddMinutes(1));
        steam.Seen(key, T0, T0.AddMinutes(20));
        steam.Ended(key, T0.AddMinutes(20));
        tray.Seen(key, T0, T0.AddMinutes(20)); // 托盘实例晚一拍才发现游戏退出
        tray.Ended(key, T0.AddMinutes(21));

        var s = Assert.Single(tray.Load().Sessions);
        Assert.Equal(TimeSpan.FromMinutes(20), s.Duration);
    }

    [Fact]
    public void ShortSessionsAreIgnored()
    {
        var log = NewLog();
        var key = PlayLog.KeyFor(7, null);
        log.Seen(key, T0, T0);
        log.Ended(key, T0.AddSeconds(20));
        Assert.Empty(log.Load().Sessions);
    }

    [Fact]
    public void StaleOpenSessionIsClosedAtLastSeenOnNextStart()
    {
        var log = NewLog();
        var key = PlayLog.KeyFor(100, T0);
        log.Seen(key, T0, T0.AddMinutes(50)); // 之后电脑关机,程序没来得及收尾

        NewLog().RecoverStale(gameRunning: true);
        Assert.NotNull(log.Load().Open);

        NewLog().RecoverStale(gameRunning: false);
        var d = log.Load();
        Assert.Null(d.Open);
        Assert.Equal(TimeSpan.FromMinutes(50), Assert.Single(d.Sessions).Duration);
    }

    [Fact]
    public void SummarySplitsSessionsAcrossDays()
    {
        var nowLocal = new DateTime(2026, 9, 30, 20, 0, 0, DateTimeKind.Local);
        var todayLocal = nowLocal.Date;
        PlaySession S(DateTime startLocal, double hours, string key) =>
            new(key, startLocal.ToUniversalTime(), startLocal.AddHours(hours).ToUniversalTime());
        var d = new PlayLogData
        {
            Sessions =
            [
                S(todayLocal.AddDays(-10), 5, "old"),             // 7 天之前
                S(todayLocal.AddHours(-1), 3, "midnight"),       // 昨天 23:00 到今天 02:00
                S(todayLocal.AddHours(10), 1.5, "today"),
            ],
            ArchivedSeconds = 3600,
            ArchivedCount = 2,
        };
        var sum = PlayLog.Summarize(d, nowLocal);
        Assert.Equal(TimeSpan.FromHours(3.5), sum.Today);
        Assert.Equal(TimeSpan.FromHours(4.5), sum.Last7Days);
        Assert.Equal(TimeSpan.FromHours(10.5), sum.Total);
        Assert.Equal(5, sum.Count);
        Assert.Equal("today", sum.Last!.Key);
    }

    [Fact]
    public void CorruptFileStartsOver()
    {
        var log = NewLog();
        Directory.CreateDirectory(_tmp);
        File.WriteAllText(log.File, "{not json");
        var key = PlayLog.KeyFor(1, T0);
        log.Seen(key, T0, T0);
        log.Ended(key, T0.AddMinutes(5));
        Assert.Single(log.Load().Sessions);
    }
}
