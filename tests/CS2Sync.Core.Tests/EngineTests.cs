using CS2Sync.Core.Scanning;
using CS2Sync.Core.Storage;
using CS2Sync.Core.Sync;

namespace CS2Sync.Core.Tests;

public sealed class EngineTests : IDisposable
{
    readonly string _tmp = Path.Combine(Path.GetTempPath(), "cs2sync-test-" + Guid.NewGuid().ToString("N"));
    readonly string _cloud;

    public EngineTests()
    {
        _cloud = Path.Combine(_tmp, "cloud");
        Directory.CreateDirectory(_cloud);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tmp, recursive: true); }
        catch (IOException) { }
    }

    sealed class Device(string root, SyncEngine engine)
    {
        public string Root { get; } = root;
        public SyncEngine Engine { get; } = engine;
        public bool GameRunning;

        public string P(string rel) => Path.Combine(Root, rel.Replace('/', Path.DirectorySeparatorChar));

        public void Write(string rel, string content, DateTime? mtime = null)
        {
            var full = P(rel);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
            if (mtime != null) File.SetLastWriteTimeUtc(full, mtime.Value);
        }

        public string? Read(string rel) => File.Exists(P(rel)) ? File.ReadAllText(P(rel)) : null;

        public async Task<SyncResult> SyncAsync(SyncMode mode = SyncMode.Auto, ConflictChoice? choice = null)
        {
            var preview = await Engine.PreviewAsync(mode, CancellationToken.None);
            return await Engine.ExecuteAsync(preview, choice, CancellationToken.None);
        }
    }

    Device NewDevice(string name, IEnumerable<string>? scopes = null, Func<DateTime>? clock = null)
    {
        var root = Path.Combine(_tmp, name, "game");
        Directory.CreateDirectory(root);
        Device? dev = null;
        var engine = new SyncEngine(new SyncFolderStore(_cloud, "CS2CloudSync"), new SyncOptions
        {
            GameDataRoot = root,
            Filter = ScopeFilter.Create(scopes ?? Scopes.DefaultEnabledIds),
            DeviceId = Guid.NewGuid().ToString("N"),
            DeviceName = name,
            StateDir = Path.Combine(_tmp, name, "state"),
            IsGameRunning = () => dev!.GameRunning,
            UtcNow = clock ?? (() => DateTime.UtcNow),
        });
        dev = new Device(root, engine);
        return dev;
    }

    [Fact]
    public async Task RefusesManifestsFromNewerFormat()
    {
        var a = NewDevice("A");
        var b = NewDevice("B");
        a.Write("Saves/1/City.cok", "v1");
        await a.SyncAsync();
        b.Write("Saves/1/City.cok", "local-b");

        // 更新版本的程序写入了新格式的清单(这里没有任何文件条目,旧程序若照旧理解就会当成"全删了")
        var (headId, head) = await a.Engine.Repo.GetHeadAsync(CancellationToken.None);
        var future = new Model.Manifest
        {
            Format = Model.Manifest.CurrentFormat + 1,
            Id = Model.Manifest.NewIdAfter(DateTime.UtcNow, "future-device", headId),
            Parent = headId,
            DeviceId = "future-device",
            DeviceName = "Future",
            CreatedUtc = DateTime.UtcNow,
        };
        await a.Engine.Repo.PushManifestAsync(future, CancellationToken.None);

        var ex = await Assert.ThrowsAsync<ManifestFormatTooNewException>(() => b.SyncAsync());
        Assert.Equal(future.Id, ex.ManifestId);
        Assert.Equal("local-b", b.Read("Saves/1/City.cok"));

        // GC 也不能按看不懂的清单去删 blob
        await Assert.ThrowsAsync<ManifestFormatTooNewException>(() => a.Engine.Repo.GcAsync(1, null, CancellationToken.None, grace: TimeSpan.Zero));
        Assert.Equal("v1", await ReadBlob(head!, "Saves/1/City.cok"));
    }

    [Fact]
    public async Task SavesAndModsRoundTripBetweenDevices()
    {
        var a = NewDevice("A");
        var b = NewDevice("B");
        var mtime = new DateTime(2026, 9, 1, 12, 0, 0, DateTimeKind.Utc);
        a.Write("Saves/123/City.cok", "city-v1", mtime);
        a.Write("Saves/123/City.cok.cid", "cid");
        a.Write(".cache/Mods/mods_subscribed/75863_2/Mod.dll", "dll");
        a.Write("Mods/Local/Local.dll", "local");
        a.Write("Player.log", "noise");

        var r1 = await a.SyncAsync();
        Assert.Equal(4, r1.Uploaded);
        Assert.NotNull(r1.NewManifestId);

        var r2 = await b.SyncAsync();
        Assert.Equal(4, r2.Downloaded);
        Assert.Equal("city-v1", b.Read("Saves/123/City.cok"));
        Assert.Equal("dll", b.Read(".cache/Mods/mods_subscribed/75863_2/Mod.dll"));
        Assert.Null(b.Read("Player.log"));
        Assert.Equal(mtime, File.GetLastWriteTimeUtc(b.P("Saves/123/City.cok")));

        // B 改存档、删掉一个 mod;A 同步后应拿到这些变化,被删文件进备份
        b.Write("Saves/123/City.cok", "city-v2");
        File.Delete(b.P("Mods/Local/Local.dll"));
        var r3 = await b.SyncAsync();
        Assert.Equal(1, r3.Uploaded);

        var r4 = await a.SyncAsync();
        Assert.Equal("city-v2", a.Read("Saves/123/City.cok"));
        Assert.Null(a.Read("Mods/Local/Local.dll"));
        Assert.Equal(1, r4.LocalDeleted);
        Assert.NotNull(r4.BackupDir);
        Assert.True(File.Exists(Path.Combine(r4.BackupDir!, "Mods", "Local", "Local.dll")));
        Assert.True(File.Exists(Path.Combine(r4.BackupDir!, "Saves", "123", "City.cok")));
        Assert.False(Directory.Exists(a.P("Mods/Local")));

        // 两边都已一致:再同步什么也不做
        var again = await a.SyncAsync();
        Assert.Null(again.NewManifestId);
        Assert.Equal(0, again.Downloaded + again.Uploaded);
    }

    [Fact]
    public async Task IdenticalContentIsUploadedOnce()
    {
        var a = NewDevice("A");
        a.Write("Mods/X/a.bin", "same");
        a.Write("Mods/Y/a.bin", "same");
        var r = await a.SyncAsync();
        Assert.Equal(1, r.Uploaded);
        var blobs = Directory.GetFiles(Path.Combine(_cloud, "CS2CloudSync", "blobs"), "*", SearchOption.AllDirectories);
        Assert.Single(blobs);
    }

    [Fact]
    public async Task ConflictKeepBothPreservesBothVersions()
    {
        var a = NewDevice("A");
        var b = NewDevice("B");
        a.Write("Saves/1/City.cok", "base");
        await a.SyncAsync();
        await b.SyncAsync();

        a.Write("Saves/1/City.cok", "from-A");
        await a.SyncAsync();
        b.Write("Saves/1/City.cok", "from-B");

        var preview = await b.Engine.PreviewAsync(SyncMode.Auto, CancellationToken.None);
        Assert.Single(preview.Plan.Conflicts);
        await Assert.ThrowsAsync<InvalidOperationException>(() => b.Engine.ExecuteAsync(preview, null, CancellationToken.None));

        await b.Engine.ExecuteAsync(preview, ConflictChoice.KeepBoth, CancellationToken.None);
        Assert.Equal("from-A", b.Read("Saves/1/City.cok"));
        var renamed = Directory.GetFiles(b.P("Saves/1"), "City (冲突 B *).cok");
        Assert.Equal("from-B", File.ReadAllText(Assert.Single(renamed)));

        await a.SyncAsync();
        Assert.Single(Directory.GetFiles(a.P("Saves/1"), "City (冲突 B *).cok"));
    }

    [Fact]
    public async Task RefusesWhileGameRunning()
    {
        var a = NewDevice("A");
        a.Write("Saves/1/City.cok", "x");
        var preview = await a.Engine.PreviewAsync(SyncMode.Auto, CancellationToken.None);
        a.GameRunning = true;
        await Assert.ThrowsAsync<GameRunningException>(() => a.Engine.ExecuteAsync(preview, null, CancellationToken.None));
    }

    [Fact]
    public async Task DisabledScopeIsLeftAloneInCloud()
    {
        var a = NewDevice("A");
        a.Write("Saves/1/City.cok", "x");
        a.Write("Mods/M/m.dll", "m");
        await a.SyncAsync();

        var savesOnly = NewDevice("S", ["saves"]);
        savesOnly.Write("Saves/1/Other.cok", "y");
        await savesOnly.SyncAsync();
        Assert.Null(savesOnly.Read("Mods/M/m.dll"));

        await a.SyncAsync();
        Assert.Equal("m", a.Read("Mods/M/m.dll"));
        Assert.Equal("y", a.Read("Saves/1/Other.cok"));
    }

    [Fact]
    public async Task RestoreOldVersionBecomesNewHead()
    {
        var a = NewDevice("A");
        var b = NewDevice("B");
        a.Write("Saves/1/City.cok", "v1");
        var first = await a.SyncAsync();
        a.Write("Saves/1/City.cok", "v2");
        a.Write("Saves/1/New.cok", "n");
        await a.SyncAsync();

        var preview = await a.Engine.PreviewRestoreAsync(first.NewManifestId!, CancellationToken.None);
        var restored = await a.Engine.ExecuteAsync(preview, null, CancellationToken.None);
        Assert.NotNull(restored.NewManifestId);
        Assert.Equal("v1", a.Read("Saves/1/City.cok"));
        Assert.Null(a.Read("Saves/1/New.cok"));

        await b.SyncAsync();
        Assert.Equal("v1", b.Read("Saves/1/City.cok"));
        Assert.Null(b.Read("Saves/1/New.cok"));

        // 恢复后再次智能同步不应把旧版本又"同步回去"
        var again = await a.SyncAsync();
        Assert.Null(again.NewManifestId);
        Assert.Equal("v1", a.Read("Saves/1/City.cok"));
    }

    [Fact]
    public async Task GcKeepsReferencedBlobsOnly()
    {
        var a = NewDevice("A");
        a.Write("Saves/1/City.cok", "v1");
        await a.SyncAsync();
        a.Write("Saves/1/City.cok", "v2");
        await a.SyncAsync();

        var gc = await a.Engine.Repo.GcAsync(1, null, CancellationToken.None, grace: TimeSpan.Zero);
        Assert.Equal(1, gc.ManifestsDeleted);
        Assert.Equal(1, gc.BlobsDeleted);

        var b = NewDevice("B");
        await b.SyncAsync();
        Assert.Equal("v2", b.Read("Saves/1/City.cok"));
    }

    [Fact]
    public async Task RejectsPathTraversalFromRemote()
    {
        var a = NewDevice("A");
        a.Write("Saves/1/x.cok", "x");
        await a.SyncAsync();

        // 伪造一个带 ../ 的清单
        var repo = a.Engine.Repo;
        var (id, head) = await repo.GetHeadAsync(CancellationToken.None);
        var evil = new Model.Manifest
        {
            Id = Model.Manifest.NewId(DateTime.UtcNow.AddMinutes(1), "evil0000"),
            Parent = id,
            Files = [head!.Files[0] with { Path = "Saves/../../escape.cok" }],
        };
        await repo.PushManifestAsync(evil, CancellationToken.None);

        var b = NewDevice("B");
        await Assert.ThrowsAsync<InvalidDataException>(() => b.SyncAsync());
        Assert.False(File.Exists(Path.Combine(_tmp, "B", "escape.cok")));
    }

    [Fact]
    public async Task ManifestArrivingBeforeBlobsFailsWithoutTouchingLocal()
    {
        // 模拟网盘客户端只同步过来了清单、文件本体还没到
        var a = NewDevice("A");
        a.Write("Saves/1/City.cok", "new");
        await a.SyncAsync();
        foreach (var f in Directory.GetFiles(Path.Combine(_cloud, "CS2CloudSync", "blobs"), "*", SearchOption.AllDirectories))
            File.Delete(f);

        var b = NewDevice("B");
        b.Write("Saves/1/Mine.cok", "mine");
        var ex = await Assert.ThrowsAsync<FileNotFoundException>(() => b.SyncAsync());
        Assert.Contains("网盘", ex.Message);
        Assert.Equal("mine", b.Read("Saves/1/Mine.cok"));
        Assert.Null(b.Read("Saves/1/City.cok"));
        Assert.Empty(Directory.GetFiles(b.P("Saves/1"), "*.cs2sync.tmp"));
        Assert.Null(b.Engine.LoadState().BaseManifestId);
    }

    string ManifestDir => Path.Combine(_cloud, "CS2CloudSync", "manifests");

    [Fact]
    public async Task NearlySimultaneousSyncsMergeBothDevicesChanges()
    {
        var a = NewDevice("A");
        var b = NewDevice("B");
        a.Write("Saves/1/A.cok", "a1");
        a.Write("Saves/1/B.cok", "b1");
        await a.SyncAsync();
        await b.SyncAsync();

        // A 先推了版本,但网盘还没把它的清单传到 B:B 基于同一个旧版本也推了一个版本
        a.Write("Saves/1/A.cok", "a2");
        var ra = await a.SyncAsync();
        var aManifest = Path.Combine(ManifestDir, ra.NewManifestId + ".json.gz");
        var hidden = aManifest + ".hidden";
        File.Move(aManifest, hidden);
        b.Write("Saves/1/B.cok", "b2");
        await b.SyncAsync();
        File.Move(hidden, aManifest);

        // 两边再各同步一次(顺序任意),双方的改动都不能丢
        await a.SyncAsync();
        await b.SyncAsync();
        await a.SyncAsync();
        foreach (var d in new[] { a, b })
        {
            Assert.Equal("a2", d.Read("Saves/1/A.cok"));
            Assert.Equal("b2", d.Read("Saves/1/B.cok"));
        }
        var (_, head) = await a.Engine.Repo.GetHeadAsync(CancellationToken.None);
        Assert.Equal("a2", await ReadBlob(head!, "Saves/1/A.cok"));
        Assert.Equal("b2", await ReadBlob(head!, "Saves/1/B.cok"));
    }

    [Fact]
    public async Task SlowClockDeviceStillBecomesNewestVersion()
    {
        var a = NewDevice("A");
        var slow = NewDevice("Slow", clock: () => DateTime.UtcNow.AddHours(-1));
        a.Write("Saves/1/City.cok", "v1");
        await a.SyncAsync();
        await slow.SyncAsync();

        slow.Write("Saves/1/City.cok", "v2-from-slow");
        var r = await slow.SyncAsync();
        var (headId, _) = await a.Engine.Repo.GetHeadAsync(CancellationToken.None);
        Assert.Equal(r.NewManifestId, headId);

        await a.SyncAsync();
        Assert.Equal("v2-from-slow", a.Read("Saves/1/City.cok"));
        var again = await slow.SyncAsync();
        Assert.Equal("v2-from-slow", slow.Read("Saves/1/City.cok"));
        Assert.Null(again.NewManifestId);
    }

    [Fact]
    public async Task ExistingOrphanFromSlowClockIsRecovered()
    {
        // 旧版本留下的问题:时钟偏慢的电脑推的版本排在最新版前面(孤儿),它的改动要能在下次同步时补上去
        var a = NewDevice("A");
        var slow = NewDevice("Slow");
        a.Write("Saves/1/City.cok", "v1");
        await a.SyncAsync();
        await slow.SyncAsync();
        slow.Write("Saves/1/City.cok", "v2-from-slow");
        var r = await slow.SyncAsync();
        // 把 Slow 的版本改名成更早的编号,模拟旧版本按本机时间取号
        var repo = slow.Engine.Repo;
        var m = await repo.GetManifestAsync(r.NewManifestId!, CancellationToken.None);
        File.Delete(Path.Combine(ManifestDir, m.Id + ".json.gz"));
        m.Id = Model.Manifest.NewId(DateTime.UtcNow.AddDays(-1), "slow0000");
        await repo.PushManifestAsync(m, CancellationToken.None);
        var st = slow.Engine.LoadState();
        st.BaseManifestId = m.Id;
        st.Save(Path.Combine(Path.GetDirectoryName(Directory.GetFiles(Path.Combine(_tmp, "Slow", "state"), "state.json", SearchOption.AllDirectories)[0])!, "state.json"));

        await slow.SyncAsync();
        Assert.Equal("v2-from-slow", slow.Read("Saves/1/City.cok"));
        await a.SyncAsync();
        Assert.Equal("v2-from-slow", a.Read("Saves/1/City.cok"));
    }

    [Fact]
    public async Task NewlyEnabledScopeDownloadsInsteadOfDeletingFromCloud()
    {
        var a = NewDevice("A");
        a.Write("Saves/1/City.cok", "x");
        a.Write("Mods/M/m.dll", "m");
        await a.SyncAsync();

        var savesOnly = NewDevice("S", ["saves"]);
        await savesOnly.SyncAsync();
        Assert.Null(savesOnly.Read("Mods/M/m.dll"));

        // 同一台电脑后来勾上了「本地 Mod」:本地没有这些 mod 不代表删掉了
        var allScopes = NewDevice("S");
        var preview = await allScopes.Engine.PreviewAsync(SyncMode.Auto, CancellationToken.None);
        Assert.Empty(preview.Plan.RemoteDeletes);
        await allScopes.Engine.ExecuteAsync(preview, null, CancellationToken.None);
        Assert.Equal("m", allScopes.Read("Mods/M/m.dll"));

        await a.SyncAsync();
        Assert.Equal("m", a.Read("Mods/M/m.dll"));
    }

    [Fact]
    public async Task EmptiedGameFolderIsFlaggedAsMassDeletion()
    {
        var a = NewDevice("A");
        for (var i = 0; i < 6; i++) a.Write($"Saves/1/C{i}.cok", "c" + i);
        await a.SyncAsync();
        Directory.Delete(a.P("Saves"), recursive: true);
        Directory.CreateDirectory(a.P("Saves"));

        var preview = await a.Engine.PreviewAsync(SyncMode.Auto, CancellationToken.None);
        Assert.Equal(6, preview.Plan.RemoteDeletes.Count);
        Assert.True(preview.LooksLikeMassDeletion);

        // 删一两个存档属于正常操作
        var b = NewDevice("B");
        await b.SyncAsync();
        File.Delete(b.P("Saves/1/C0.cok"));
        Assert.False((await b.Engine.PreviewAsync(SyncMode.Auto, CancellationToken.None)).LooksLikeMassDeletion);
    }

    [Fact]
    public async Task RemoteChangeAfterPreviewLeavesLocalUntouched()
    {
        var a = NewDevice("A");
        var b = NewDevice("B");
        a.Write("Saves/1/City.cok", "v1");
        await a.SyncAsync();
        await b.SyncAsync();

        a.Write("Saves/1/City.cok", "v2");
        await a.SyncAsync();
        b.Write("Saves/1/Mine.cok", "mine");
        var preview = await b.Engine.PreviewAsync(SyncMode.Auto, CancellationToken.None);
        Assert.Single(preview.Plan.Downloads);

        a.Write("Saves/1/Other.cok", "o");
        await a.SyncAsync();
        await Assert.ThrowsAsync<RemoteChangedException>(() => b.Engine.ExecuteAsync(preview, null, CancellationToken.None));
        Assert.Equal("v1", b.Read("Saves/1/City.cok"));
    }

    [Fact]
    public async Task GcSparesRecentlyUploadedUnreferencedBlobs()
    {
        var a = NewDevice("A");
        a.Write("Saves/1/City.cok", "v1");
        await a.SyncAsync();
        a.Write("Saves/1/City.cok", "v2");
        await a.SyncAsync();

        var gc = await a.Engine.Repo.GcAsync(1, null, CancellationToken.None);
        Assert.Equal(1, gc.ManifestsDeleted);
        Assert.Equal(0, gc.BlobsDeleted);
        Assert.Equal(1, gc.BlobsKeptRecent);

        var later = await a.Engine.Repo.GcAsync(1, null, CancellationToken.None, utcNow: DateTime.UtcNow.AddDays(2));
        Assert.Equal(1, later.BlobsDeleted);
    }

    async Task<string> ReadBlob(Model.Manifest m, string path)
    {
        var hash = m.Files.Single(f => f.Path == path).Hash;
        return await File.ReadAllTextAsync(Path.Combine(_cloud, "CS2CloudSync", RemoteRepo.BlobPath(hash).Replace('/', Path.DirectorySeparatorChar)));
    }
}
