using GameCloudSync.Core.Models;
using GameCloudSync.Core.Services;

namespace GameCloudSync.Core.Tests;

public sealed class RestoreSnapshotTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"gcs_snap_{Guid.NewGuid():N}");
    private readonly string _save;
    private readonly AppConfig _config;
    private readonly GameConfig _game;
    private readonly BackupService _service;

    public RestoreSnapshotTests()
    {
        _save = Path.Combine(_root, "save");
        Directory.CreateDirectory(_save);
        _config = new AppConfig { CloudRoot = Path.Combine(_root, "cloud") };
        _game = new GameConfig { Name = "game", Save = _save };
        _service = new BackupService(snapshotRoot: Path.Combine(_root, "snapshots"));
        var backup = Path.Combine(_config.CloudRoot, "game", "save_20260101_120000");
        Directory.CreateDirectory(backup);
        File.WriteAllText(Path.Combine(backup, "slot.sav"), "cloud progress");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* ignore */ }
    }

    private string LocalSave() => File.ReadAllText(Path.Combine(_save, "slot.sav"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NestedSave_RefusesBackupAndRestoreWithoutChangingEitherGame(bool parent)
    {
        var other = parent ? _root : Path.Combine(_save, "profile");
        Directory.CreateDirectory(other);
        var second = Path.Combine(other, "second.sav");
        File.WriteAllText(second, "separate progress");
        File.WriteAllText(Path.Combine(_save, "slot.sav"), "mine");
        _config.Games = [_game, new GameConfig { Name = "other", Save = other, Paused = true }];
        var result = await _service.RunBackupAsync(_game, _config, "", _ => { });
        Assert.Empty(result.Succeeded);
        Assert.Single(result.Failures);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.RestoreFromOneDriveAsync(_game, "save_20260101_120000", _config, _ => { }));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.PlanSyncAsync(_game, _config, ""));
        Assert.Equal("mine", LocalSave());
        Assert.Equal("separate progress", File.ReadAllText(second));
        Assert.Empty(_service.ListRestoreSnapshots(_game));
        Assert.Single(Directory.GetDirectories(Path.Combine(_config.CloudRoot, "game")));
    }

    [Fact]
    public async Task Restore_RejectsSnapshotInsideSaveBeforeWritingAnything()
    {
        File.WriteAllText(Path.Combine(_save, "slot.sav"), "mine");
        var nested = Path.Combine(_save, "snapshots");
        var service = new BackupService(snapshotRoot: nested);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RestoreFromOneDriveAsync(_game, "save_20260101_120000", _config, _ => { }));
        Assert.Equal("mine", LocalSave());
        Assert.False(Directory.Exists(nested));
    }

    [Fact]
    public async Task Undo_RejectsSnapshotFromAnotherGame()
    {
        File.WriteAllText(Path.Combine(_save, "slot.sav"), "mine");
        var foreign = Path.Combine(_root, "snapshots", "other", "pre-restore_20260101_120000_000");
        Directory.CreateDirectory(foreign);
        File.WriteAllText(Path.Combine(foreign, "slot.sav"), "other");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _service.RestoreFromSnapshotAsync(_game, foreign, _ => { }, config: _config));
        Assert.Equal("mine", LocalSave());
        Assert.Empty(_service.ListRestoreSnapshots(_game));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OverlappingCopy_RefusesBeforeDestinationCleanup(bool parent)
    {
        var dest = parent ? _root : Path.Combine(_save, "sub");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(_save, "slot.sav"), "local");
        var marker = Path.Combine(dest, "keep");
        File.WriteAllText(marker, "unchanged");
        await Assert.ThrowsAsync<IOException>(() =>
            Util.FileUtil.CopyDirectoryConsistentAsync(_save, dest, attempts: 1));
        Assert.Equal("local", LocalSave());
        Assert.Equal("unchanged", File.ReadAllText(marker));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyRestoreSource_LeavesLocalSaveAndHistoryIntact(bool snapshot)
    {
        File.WriteAllText(Path.Combine(_save, "slot.sav"), "only copy");
        var empty = snapshot
            ? Path.Combine(_root, "snapshots", "game", "pre-restore_20260101_120000_000")
            : Path.Combine(_config.CloudRoot, "game", "save_empty");
        Directory.CreateDirectory(Path.Combine(empty, "nested"));

        await Assert.ThrowsAsync<InvalidDataException>(() => snapshot
            ? _service.RestoreFromSnapshotAsync(_game, empty, _ => { })
            : _service.RestoreFromOneDriveAsync(_game, "save_empty", _config, _ => { }));

        Assert.Equal("only copy", LocalSave());
        Assert.True(Directory.Exists(empty));
        Assert.Empty(Directory.GetDirectories(_root, ".gcs-*"));
        Assert.Equal(snapshot ? 1 : 0, _service.ListRestoreSnapshots(_game).Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GameSavesDuringDownload_AbortsEvenWhenInitiallyEmpty(bool existing)
    {
        var slot = Path.Combine(_save, "slot.sav");
        if (existing)
            File.WriteAllText(slot, "original");
        var server = new FakeWebDavServer
        {
            Respond = async request =>
            {
                if (request.Method.Method == "PROPFIND")
                    return new HttpResponseMessage((System.Net.HttpStatusCode)207)
                    {
                        Content = new StringContent("""
                            <d:multistatus xmlns:d="DAV:"><d:response>
                              <d:href>/dav/game/save_test/slot.sav</d:href>
                              <d:propstat><d:prop/><d:status>HTTP/1.1 200 OK</d:status></d:propstat>
                            </d:response></d:multistatus>
                            """)
                    };
                await File.WriteAllTextAsync(slot, "new game progress");
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("old cloud") };
            }
        };
        var service = server.CreateBackupService(Path.Combine(_root, "snapshots"));
        _config.WebDavUrl = server.Url;
        await Assert.ThrowsAsync<IOException>(() =>
            service.RestoreFromWebDavAsync(_game, "save_test", _config, "", _ => { }));
        Assert.Equal("new game progress", LocalSave());
        Assert.Empty(service.ListRestoreSnapshots(_game));
        Assert.Empty(Directory.GetDirectories(_root, ".gcs-*"));
    }

    [Fact]
    public async Task GameRewritesSameSizeAndTimeDuringDownload_PreservesNewContent()
    {
        var slot = Path.Combine(_save, "slot.sav");
        File.WriteAllText(slot, "AAAA");
        var time = File.GetLastWriteTimeUtc(slot);
        var server = new FakeWebDavServer();
        server.Respond = req =>
        {
            if (req.Method.Method == "PROPFIND")
                return Task.FromResult<HttpResponseMessage?>(FakeWebDavServer.Listing("/dav/game/save_test/slot.sav"));
            File.WriteAllText(slot, "BBBB");
            File.SetLastWriteTimeUtc(slot, time);
            return Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                { Content = new StringContent("download") });
        };
        _config.WebDavUrl = server.Url;
        var service = server.CreateBackupService(Path.Combine(_root, "snapshots"));
        await Assert.ThrowsAsync<IOException>(() =>
            service.RestoreFromWebDavAsync(_game, "save_test", _config, "", _ => { }));
        Assert.Equal("BBBB", LocalSave());
        Assert.Empty(Directory.GetDirectories(_root, ".gcs-*"));
    }

    [Fact]
    public async Task RollbackStateUnavailable_RefusesBeforeReplacingOriginal()
    {
        var unavailable = new SyncBaselineStore(Path.Combine(_root, "missing-state-dir"));
        var service = new BackupService(snapshotRoot: Path.Combine(_root, "snapshots"), baselines: unavailable);
        File.WriteAllText(Path.Combine(_save, "slot.sav"), "mine");
        await Assert.ThrowsAsync<IOException>(() =>
            service.RestoreFromOneDriveAsync(_game, "save_20260101_120000", _config, _ => { }, fromHistory: true));
        Assert.Equal("mine", LocalSave());
        Assert.False(unavailable.NeedsManualSync(_game.Name));
        Assert.Empty(service.ListRestoreSnapshots(_game));
    }

    [Fact]
    public async Task FailedRollback_RestoresPreviousSyncStateOnDisk()
    {
        var state = new SyncBaselineStore(_root);
        state.Set(_game.Name, 1234);
        var service = new BackupService(snapshotRoot: Path.Combine(_root, "snapshots"), baselines: state);
        Directory.CreateDirectory(Path.Combine(_config.CloudRoot, "game", "save_empty"));
        File.WriteAllText(Path.Combine(_save, "slot.sav"), "mine");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.RestoreFromOneDriveAsync(_game, "save_empty", _config, _ => { }, fromHistory: true));
        Assert.Equal(1234, new SyncBaselineStore(_root).Get(_game.Name));
        Assert.Equal("mine", LocalSave());
        Assert.Empty(service.ListRestoreSnapshots(_game));
    }

    [Fact]
    public async Task WebDavRollback_ProtectionFollowsRenameAndIsClearedOnRemoval()
    {
        var state = new SyncBaselineStore(_root);
        var server = new FakeWebDavServer();
        server.Respond = req => Task.FromResult<HttpResponseMessage?>(req.Method.Method == "PROPFIND"
            ? FakeWebDavServer.Listing("/dav/game/save_test/slot.sav")
            : new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("older") });
        var service = server.CreateBackupService(Path.Combine(_root, "snapshots"), state);
        _config.WebDavUrl = server.Url;
        await service.RestoreFromWebDavAsync(_game, "save_test", _config, "", _ => { }, fromHistory: true);
        Assert.Equal("older", LocalSave());
        Assert.True(new SyncBaselineStore(_root).NeedsManualSync(_game.Name));
        state.Rename("game", "other");
        Assert.False(state.NeedsManualSync("game"));
        Assert.True(new SyncBaselineStore(_root).NeedsManualSync("OTHER"));
        state.Remove("other");
        Assert.False(new SyncBaselineStore(_root).NeedsManualSync("other"));
    }

    [Fact]
    public async Task Restore_KeepsOverwrittenLocalSave_AndItCanBeRestoredBack()
    {
        await File.WriteAllTextAsync(Path.Combine(_save, "slot.sav"), "local progress");

        await _service.RestoreFromOneDriveAsync(_game, "save_20260101_120000", _config, _ => { });

        Assert.Equal("cloud progress", LocalSave());
        var snapshot = Assert.Single(_service.ListRestoreSnapshots(_game));
        Assert.Equal("local progress", await File.ReadAllTextAsync(Path.Combine(snapshot.Path, "slot.sav")));

        await _service.RestoreFromSnapshotAsync(_game, snapshot.Path, _ => { });

        Assert.Equal("local progress", LocalSave());
        // Undoing is itself undoable: the cloud version became the newest snapshot.
        var snapshots = _service.ListRestoreSnapshots(_game);
        Assert.Equal(2, snapshots.Count);
        Assert.Equal("cloud progress", await File.ReadAllTextAsync(Path.Combine(snapshots[0].Path, "slot.sav")));
    }

    [Fact]
    public async Task CancelledRestore_IsReportedAsCancelled_AndLeavesSaveAndNoSnapshot()
    {
        await File.WriteAllTextAsync(Path.Combine(_save, "slot.sav"), "local progress");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();

        // Not wrapped as "the snapshot could not be saved": the window tells a cancel from a failure.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _service.RestoreFromOneDriveAsync(_game, "save_20260101_120000", _config, _ => { }, cancel.Token));

        Assert.Equal("local progress", LocalSave());
        Assert.Empty(_service.ListRestoreSnapshots(_game));
    }

    [Fact]
    public async Task FailedRestore_LeavesSaveAndNoSnapshot()
    {
        await File.WriteAllTextAsync(Path.Combine(_save, "slot.sav"), "local progress");

        await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
            _service.RestoreFromOneDriveAsync(_game, "save_missing", _config, _ => { }));

        Assert.Equal("local progress", LocalSave());
        Assert.Empty(_service.ListRestoreSnapshots(_game));
    }

    [Fact]
    public async Task Snapshots_KeepOnlyTheNewest()
    {
        var custom = Path.Combine(_root, "snapshots", "game", "pre-restore_001_mine");
        Directory.CreateDirectory(custom);
        File.WriteAllText(Path.Combine(custom, "keep"), "not a snapshot");
        for (var i = 0; i < Constants.MaxRestoreSnapshots + 2; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(_save, "slot.sav"), $"local {i}");
            await _service.RestoreFromOneDriveAsync(_game, "save_20260101_120000", _config, _ => { });
        }

        var snapshots = _service.ListRestoreSnapshots(_game);
        Assert.Equal(Constants.MaxRestoreSnapshots, snapshots.Count);
        Assert.Equal("not a snapshot", File.ReadAllText(Path.Combine(custom, "keep")));
        Assert.Equal($"local {Constants.MaxRestoreSnapshots + 1}",
            await File.ReadAllTextAsync(Path.Combine(snapshots[0].Path, "slot.sav")));
    }

    [Fact]
    public async Task Restore_WithNoLocalSave_TakesNoSnapshot()
    {
        await _service.RestoreFromOneDriveAsync(_game, "save_20260101_120000", _config, _ => { });

        Assert.Equal("cloud progress", LocalSave());
        Assert.Empty(_service.ListRestoreSnapshots(_game));
    }

    [Theory]
    [InlineData("save_20260512_143000_mtime1715500200", 1715500200)]
    [InlineData("save_20260512_143000", 0)]
    public void GetBackupMTime_WebDavName_UsesEncodedMTimeElseTimestamp(string name, long encoded)
    {
        var expected = encoded > 0
            ? encoded
            : new DateTimeOffset(new DateTime(2026, 5, 12, 14, 30, 0, DateTimeKind.Local)).ToUnixTimeSeconds();
        Assert.Equal(expected, BackupService.GetBackupMTime(new BackupSource("WebDAV", Constants.MethodWebDav, name)));
    }
}
