using CS2Sync.Core.Model;
using CS2Sync.Core.Sync;

namespace CS2Sync.Core.Tests;

public class PlannerTests
{
    static FileEntry E(string path, string hash) => new(path, hash, hash.Length, 1);

    static Dictionary<string, FileEntry> M(params FileEntry[] es) => FileMap.From(es);

    static bool All(string _) => true;

    [Fact]
    public void FirstSyncUnionsBothSidesAndFlagsDifferences()
    {
        var local = M(E("Saves/a.cok", "11"), E("Saves/same.cok", "33"), E("Saves/diff.cok", "44"));
        var remote = M(E("Saves/b.cok", "22"), E("Saves/same.cok", "33"), E("Saves/diff.cok", "55"));
        var plan = SyncPlanner.Plan(SyncMode.Auto, null, local, remote, All);
        Assert.Equal(new[] { "Saves/a.cok" }, plan.Uploads.Select(u => u.Path));
        Assert.Equal(new[] { "Saves/b.cok" }, plan.Downloads.Select(u => u.Path));
        Assert.Equal(new[] { "Saves/diff.cok" }, plan.Conflicts.Select(c => c.Path));
        Assert.Empty(plan.LocalDeletes);
        Assert.Empty(plan.RemoteDeletes);
        Assert.Equal(1, plan.Unchanged);
    }

    [Fact]
    public void OneSidedChangesPropagateIncludingDeletes()
    {
        var b = M(E("a", "1"), E("b", "2"), E("c", "3"), E("d", "4"));
        var local = M(E("a", "1x"), E("c", "3"), E("d", "4"));          // 改了 a,删了 b
        var remote = M(E("a", "1"), E("b", "2"), E("d", "4x"), E("e", "5")); // 删了 c,改了 d,加了 e
        var plan = SyncPlanner.Plan(SyncMode.Auto, b, local, remote, All);
        Assert.Equal(new[] { "a" }, plan.Uploads.Select(u => u.Path));
        Assert.Equal(new[] { "b" }, plan.RemoteDeletes);
        Assert.Equal(new[] { "c" }, plan.LocalDeletes);
        Assert.Equal(new[] { "d", "e" }, plan.Downloads.Select(u => u.Path));
        Assert.Empty(plan.Conflicts);
    }

    [Fact]
    public void BothChangedIsConflictButConvergentChangeIsNot()
    {
        var b = M(E("a", "1"), E("b", "2"), E("c", "3"));
        var local = M(E("a", "1L"), E("b", "2same"));
        var remote = M(E("a", "1R"), E("b", "2same"), E("c", "3R"));
        var plan = SyncPlanner.Plan(SyncMode.Auto, b, local, remote, All);
        Assert.Equal(new[] { "a", "c" }, plan.Conflicts.Select(c => c.Path)); // c: 本地删、云端改
        Assert.True(plan.Uploads.Count == 0 && plan.Downloads.Count == 0);
    }

    [Fact]
    public void OutOfScopeEntriesAreNeverTouched()
    {
        var local = M(E("Saves/a", "1"));
        var remote = M(E("Mods/x", "9"));
        var plan = SyncPlanner.Plan(SyncMode.UploadOnly, null, local, remote, p => p.StartsWith("Saves/"));
        Assert.Empty(plan.RemoteDeletes);
        var merged = SyncPlanner.MergedRemote(remote, remote, p => p.StartsWith("Saves/"), plan);
        Assert.Equal(new[] { "Mods/x", "Saves/a" }, merged.Keys.Order());
    }

    [Fact]
    public void DownloadOnlyMirrorsRemote()
    {
        var local = M(E("a", "1"), E("extra", "2"));
        var remote = M(E("a", "1R"));
        var plan = SyncPlanner.Plan(SyncMode.DownloadOnly, null, local, remote, All);
        Assert.Equal(new[] { "a" }, plan.Downloads.Select(d => d.Path));
        Assert.Equal(new[] { "extra" }, plan.LocalDeletes);
    }

    [Fact]
    public void KeepBothRenamesLocalAndDownloadsRemote()
    {
        var local = M(E("Saves/City.cok.cid", "L"));
        var remote = M(E("Saves/City.cok.cid", "R"));
        var plan = SyncPlanner.Plan(SyncMode.Auto, null, local, remote, All);
        SyncPlanner.ResolveConflicts(plan, ConflictChoice.KeepBoth, "PC 1", new DateTime(2026, 9, 28, 10, 30, 0));
        var (from, to) = Assert.Single(plan.LocalRenames);
        Assert.Equal("Saves/City.cok.cid", from);
        Assert.Equal("Saves/City (冲突 PC_1 20260928-103000).cok.cid", to);
        Assert.Equal(to, Assert.Single(plan.Uploads).Path);
        Assert.Equal("R", Assert.Single(plan.Downloads).Hash);
        Assert.Empty(plan.Conflicts);
    }

    [Fact]
    public void PathsAreCaseInsensitive()
    {
        var local = M(E("Saves/CITY.cok", "1"));
        var remote = M(E("saves/city.cok", "1"));
        var plan = SyncPlanner.Plan(SyncMode.Auto, null, local, remote, All);
        Assert.True(plan.IsEmpty);
    }
}
