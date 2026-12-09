using CS2Sync.Core.Backups;
using CS2Sync.Core.Storage;
using CS2Sync.Core.Sync;

namespace CS2Sync.Core.Tests;

public sealed class BackupTests : IDisposable
{
    readonly string _tmp = Path.Combine(Path.GetTempPath(), "cs2sync-bk-" + Guid.NewGuid().ToString("N"));
    string Game => Path.Combine(_tmp, "game");
    string State => Path.Combine(_tmp, "state");

    public BackupTests() => Directory.CreateDirectory(Game);

    public void Dispose()
    {
        try { Directory.Delete(_tmp, recursive: true); }
        catch (IOException) { }
    }

    string Write(string rel, string content, DateTime? mtime = null)
    {
        var full = Path.Combine(Game, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        File.SetLastWriteTimeUtc(full, mtime ?? DateTime.UtcNow.AddMinutes(-5));
        return full;
    }

    [Fact]
    public async Task SnapshotCopiesOnlyChangedStableSaves()
    {
        var snaps = new SnapshotService(State, Game);
        var now = new DateTime(2026, 9, 28, 12, 0, 0, DateTimeKind.Utc);
        Write("Saves/1/A.cok", "a1", now.AddMinutes(-5));
        Write("Saves/1/B.cok", "b1", now.AddMinutes(-5));
        Write("Mods/x.dll", "mod", now.AddMinutes(-5));

        var first = await snaps.TakeAsync("定时", TimeSpan.FromSeconds(10), now, CancellationToken.None);
        Assert.NotNull(first);
        var e1 = Assert.Single(LocalBackups.List(State));
        Assert.Equal(BackupKind.InGame, e1.Kind);
        Assert.Equal(new[] { "Saves/1/A.cok", "Saves/1/B.cok" }, e1.Files);
        Assert.Equal("定时", e1.Note);

        // 没变化:不拍
        Assert.Null(await snaps.TakeAsync("定时", TimeSpan.FromSeconds(10), now.AddMinutes(10), CancellationToken.None));

        // A 刚改过、还在写:不拍
        Write("Saves/1/A.cok", "a2", now.AddMinutes(10));
        Assert.Null(await snaps.TakeAsync("定时", TimeSpan.FromSeconds(10), now.AddMinutes(10).AddSeconds(3), CancellationToken.None));

        // 稳定后只拷贝 A
        Assert.NotNull(await snaps.TakeAsync("定时", TimeSpan.FromSeconds(10), now.AddMinutes(11), CancellationToken.None));
        var latest = LocalBackups.List(State)[0];
        Assert.Equal(new[] { "Saves/1/A.cok" }, latest.Files);
    }

    [Fact]
    public async Task RestorePutsFilesBackAndKeepsCurrentAsSafetyCopy()
    {
        var now = new DateTime(2026, 9, 28, 12, 0, 0, DateTimeKind.Utc);
        var file = Write("Saves/1/A.cok", "old", now.AddMinutes(-5));
        await new SnapshotService(State, Game).TakeAsync("定时", TimeSpan.Zero, now, CancellationToken.None);
        File.WriteAllText(file, "broken");

        var entry = LocalBackups.List(State).Single();
        var safety = new BackupSession(LocalBackups.BackupsDir(State), Game, now.AddHours(1).ToLocalTime());
        Assert.Equal(1, LocalBackups.Restore(entry, Game, safety));
        Assert.Equal("old", File.ReadAllText(file));
        Assert.Equal("broken", File.ReadAllText(Path.Combine(safety.Dir, "Saves", "1", "A.cok")));
        Assert.Equal(2, LocalBackups.List(State).Count);
    }

    [Fact]
    public void EnforceLimitsKeepsNewestPerKindAndRespectsSize()
    {
        void Make(string kindDir, string name, int bytes)
        {
            var d = Path.Combine(State, kindDir, name, "Saves");
            Directory.CreateDirectory(d);
            File.WriteAllBytes(Path.Combine(d, "x.cok"), new byte[bytes]);
        }
        Make("backups", "20260901-000000", 100);
        Make("backups", "20260902-000000", 100);
        Make("backups", "20260903-000000", 100);
        Make("snapshots", "20260901-000000", 1000);
        Make("snapshots", "20260904-000000", 1000);

        LocalBackups.EnforceLimits(State, keepPerKind: 2, maxBytes: 1200);
        var left = LocalBackups.List(State).Select(e => $"{e.Kind}:{e.Time:MMdd}").ToList();
        // 每类最多 2 份 → 删 backups/0901;总量 2200 超上限 1200 → 从最旧的 snapshots/0901 删起,降到 1200 即停
        Assert.Equal(new[] { "InGame:0904", "PreSync:0903", "PreSync:0902" }, left);
    }

    [Fact]
    public void ImportPicksMostRecentAccountFolderAndAvoidsOverwrite()
    {
        Write("Saves/111/Old.cok", "x", DateTime.UtcNow.AddDays(-10));
        Write("Saves/222/New.cok", "y", DateTime.UtcNow.AddMinutes(-1));
        var ext = Path.Combine(_tmp, "ext");
        Directory.CreateDirectory(ext);
        File.WriteAllText(Path.Combine(ext, "New.cok"), "friend");
        File.WriteAllText(Path.Combine(ext, "New.cok.cid"), "cid");

        var r = SaveImporter.Import(Game, [Path.Combine(ext, "New.cok")], new DateTime(2026, 9, 28, 10, 30, 0));
        var target = Assert.Single(r).Target;
        Assert.Equal(Path.Combine(Game, "Saves", "222", "New (导入 20260928-1030).cok"), target);
        Assert.Equal("friend", File.ReadAllText(target));
        Assert.Equal("cid", File.ReadAllText(target + ".cid"));
        Assert.Equal("y", File.ReadAllText(Path.Combine(Game, "Saves", "222", "New.cok")));
    }

    [Fact]
    public void ImportWithoutSaveFolderFailsClearly() =>
        Assert.Throws<DirectoryNotFoundException>(() => SaveImporter.Import(Game, ["a.cok"], DateTime.Now));

    [Fact]
    public async Task SyncLockIsExclusive()
    {
        var file = Path.Combine(State, "sync.lock");
        using var first = await SyncLock.AcquireAsync(file, null, CancellationToken.None);
        var waited = false;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SyncLock.AcquireAsync(file, () => waited = true, cts.Token));
        Assert.True(waited);
    }

    [Fact]
    public async Task VerifyReportsMissingBlobs()
    {
        var cloud = Path.Combine(_tmp, "cloud");
        Directory.CreateDirectory(cloud);
        Write("Saves/1/A.cok", "a");
        Write("Saves/1/B.cok", "b");
        var engine = new SyncEngine(new SyncFolderStore(cloud, "R"), new SyncOptions
        {
            GameDataRoot = Game,
            Filter = Scanning.ScopeFilter.Create(["saves"]),
            DeviceId = "dev00000",
            DeviceName = "T",
            StateDir = State,
            IsGameRunning = () => false,
        });
        var preview = await engine.PreviewAsync(SyncMode.Auto, CancellationToken.None);
        var result = await engine.ExecuteAsync(preview, null, CancellationToken.None);

        var ok = await engine.Repo.VerifyAsync(null, CancellationToken.None);
        Assert.Equal((1, 2, 0, 0), (ok.Versions, ok.Blobs, ok.Missing, ok.SizeMismatch));

        File.Delete(Directory.GetFiles(Path.Combine(cloud, "R", "blobs"), "*", SearchOption.AllDirectories)[0]);
        var bad = await engine.Repo.VerifyAsync(null, CancellationToken.None);
        Assert.Equal(1, bad.Missing);
        Assert.Equal(new[] { result.NewManifestId! }, bad.AffectedVersions);
    }
}
