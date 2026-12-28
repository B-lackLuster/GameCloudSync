using System.Net;
using GameCloudSync.Core.Models;
using GameCloudSync.Core.Services;
using GameCloudSync.Core.Util;

namespace GameCloudSync.Core.Tests;

public sealed class BackupPublishTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"gcs_pub_{Guid.NewGuid():N}");
    private readonly string _save;
    private readonly string _cloud;

    public BackupPublishTests()
    {
        _save = Path.Combine(_root, "save");
        _cloud = Path.Combine(_root, "cloud");
        Directory.CreateDirectory(_save);
        Directory.CreateDirectory(_cloud);
        for (var i = 0; i < 12; i++)
            File.WriteAllText(Path.Combine(_save, $"slot{i:00}.sav"), new string('x', 50_000));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* ignore */ }
    }

    private GameConfig Game(params string[] methods) => new()
    {
        Name = "game",
        Save = _save,
        BackupMethods = methods.ToList()
    };

    [Fact]
    public async Task OneDrive_FileHeldOpenByRunningGame_IsStillBackedUp()
    {
        var config = new AppConfig { CloudRoot = _cloud };
        // Games commonly keep their save open for writing while allowing others to read it.
        await using var held = new FileStream(Path.Combine(_save, "slot05.sav"), FileMode.Open,
            FileAccess.ReadWrite, FileShare.ReadWrite);

        var result = await new BackupService().PerformBackupAsync(Game(Constants.MethodOneDrive), config, "", _ => { });

        Assert.Equal(new[] { "OneDrive" }, result);
        var backup = Assert.Single(Directory.GetDirectories(Path.Combine(_cloud, "game")));
        Assert.Equal(12, Directory.GetFiles(backup).Length);
    }

    [Fact]
    public async Task OneDrive_FailedCopy_LeavesNoBackupThatLooksComplete()
    {
        var config = new AppConfig { CloudRoot = _cloud };
        var service = new BackupService();
        Assert.Single(await service.PerformBackupAsync(Game(Constants.MethodOneDrive), config, "", _ => { }));
        var good = Assert.Single(Directory.GetDirectories(Path.Combine(_cloud, "game")));
        await Task.Delay(1100);

        List<string> result;
        await using (new FileStream(Path.Combine(_save, "slot07.sav"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            result = await service.PerformBackupAsync(Game(Constants.MethodOneDrive), config, "", _ => { });
        }

        Assert.Empty(result);
        Assert.Equal(new[] { good }, Directory.GetDirectories(Path.Combine(_cloud, "game")));
        var latest = await service.FindLatestSourceAsync(Game(Constants.MethodOneDrive), config, "");
        Assert.Equal(good, latest!.Path);
    }

    [Fact]
    public async Task WebDav_UploadsUnderIncompleteNameThenRenames()
    {
        var server = new FakeWebDavServer();
        var config = new AppConfig { WebDavUrl = server.Url };

        var result = await server.CreateBackupService().PerformBackupAsync(Game(Constants.MethodWebDav), config, "", _ => { });

        Assert.Equal(new[] { "WebDAV" }, result);
        Assert.Equal(12, server.Puts.Count());
        Assert.All(server.Puts, put => Assert.StartsWith("/dav/game/incomplete_save_", put.Path));
        var move = Assert.Single(server.Requests, r => r.Method == "MOVE");
        Assert.StartsWith("/dav/game/incomplete_save_", move.Path);
        Assert.Matches(@"^/dav/game/save_\d{8}_\d{6}_mtime\d+/$", move.Destination);
        Assert.Equal("F", move.Overwrite);
    }

    [Fact]
    public async Task WebDav_FailedUpload_IsNeverPublishedAndIsRemoved()
    {
        var server = new FakeWebDavServer
        {
            Respond = req => Task.FromResult<HttpResponseMessage?>(req.Method.Method == "PUT" && req.RequestUri!.AbsolutePath.EndsWith("slot03.sav")
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : null)
        };

        var result = await server.CreateBackupService()
            .PerformBackupAsync(Game(Constants.MethodWebDav), new AppConfig { WebDavUrl = server.Url }, "", _ => { });

        Assert.Empty(result);
        Assert.DoesNotContain(server.Requests, r => r.Method == "MOVE");
        Assert.DoesNotContain(server.Requests, r => r.Path.StartsWith("/dav/game/save_"));
        var delete = Assert.Single(server.Requests, r => r.Method == "DELETE");
        Assert.Matches(@"^/dav/game/incomplete_save_.*/$", delete.Path);
    }

    [Fact]
    public async Task WebDav_ServerWithoutMove_FallsBackToUploadInPlace()
    {
        var server = new FakeWebDavServer
        {
            Respond = req => Task.FromResult<HttpResponseMessage?>(req.Method.Method == "MOVE"
                ? new HttpResponseMessage(HttpStatusCode.MethodNotAllowed)
                : null)
        };
        var service = server.CreateBackupService();
        var config = new AppConfig { WebDavUrl = server.Url };

        Assert.Equal(new[] { "WebDAV" }, await service.PerformBackupAsync(Game(Constants.MethodWebDav), config, "", _ => { }));
        Assert.Equal(12, server.Puts.Count(p => p.Path.StartsWith("/dav/game/save_")));
        Assert.Contains(server.Requests, r => r.Method == "DELETE" && r.Path.StartsWith("/dav/game/incomplete_save_"));

        // Remembered for the server: the next backup skips the doomed MOVE attempt.
        server.Requests.Clear();
        await Task.Delay(1100);
        Assert.Equal(new[] { "WebDAV" }, await service.PerformBackupAsync(Game(Constants.MethodWebDav), config, "", _ => { }));
        Assert.DoesNotContain(server.Requests, r => r.Method == "MOVE" || r.Path.Contains("incomplete_"));
    }

    [Fact]
    public async Task WebDav_NameCollision_RenamesWithoutOverwritingOrUploadingTwice()
    {
        var moves = 0;
        var server = new FakeWebDavServer
        {
            Respond = req => Task.FromResult<HttpResponseMessage?>(req.Method.Method == "MOVE" && ++moves == 1
                ? new HttpResponseMessage(HttpStatusCode.PreconditionFailed) : null)
        };
        var result = await server.CreateBackupService().RunBackupAsync(Game("webdav"),
            new AppConfig { WebDavUrl = server.Url }, "", _ => { });
        Assert.False(result.HasFailures);
        var requests = server.Requests.Where(r => r.Method == "MOVE").ToArray();
        Assert.Equal(2, requests.Length);
        Assert.All(requests, r => Assert.Equal("F", r.Overwrite));
        Assert.Equal(requests[0].Destination!.Replace("_mtime", "_2_mtime"), requests[1].Destination);
        Assert.Equal(12, server.Puts.Count());
        Assert.DoesNotContain(server.Requests, r => r.Method == "DELETE");
    }

    [Theory]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(503)]
    public async Task WebDav_MoveFailure_NeverWritesOrDeletesThePublishedFolder(int status)
    {
        var server = new FakeWebDavServer
        {
            Respond = req => Task.FromResult<HttpResponseMessage?>(req.Method.Method == "MOVE"
                ? new HttpResponseMessage((HttpStatusCode)status) : null)
        };
        var service = server.CreateBackupService();
        var config = new AppConfig { WebDavUrl = server.Url };
        var result = await service.RunBackupAsync(Game("webdav"), config, "", _ => { });
        Assert.Contains(status.ToString(), Assert.Single(result.Failures).Message);
        Assert.DoesNotContain(server.Requests, r => r.Path.StartsWith("/dav/game/save_"));
        server.Requests.Clear();
        server.Respond = null;
        Assert.Single(await service.PerformBackupAsync(Game("webdav"), config, "", _ => { }));
        Assert.Contains(server.Requests, r => r.Method == "MOVE");
    }

    [Fact]
    public async Task WebDav_IncompleteFallback_DoesNotAppearInHistoryOrDisplaceAGoodBackup()
    {
        const string partial = "save_20261201_120000_p0123456_0123456789abcdef0123456789abcdef_mtime1700000000";
        const string good = "save_20261101_120000_mtime1690000000";
        var server = new FakeWebDavServer
        {
            Respond = req => Task.FromResult<HttpResponseMessage?>(req.Method.Method == "PROPFIND"
                ? FakeWebDavServer.Listing("/dav/game/", $"/dav/game/{partial}/", $"/dav/game/{good}/",
                    "/dav/game/save_private/", "/dav/game/save_20261102_120000_mtime1690010000")
                : null)
        };
        var service = server.CreateBackupService();
        var game = Game("webdav");
        game.MaxBackups = 1;
        var config = new AppConfig { WebDavUrl = server.Url };
        var names = await service.ListWebDavBackupsOrThrowAsync(game, config, "");
        Assert.Equal(good, names[0].Name);
        Assert.DoesNotContain(names, entry => entry.Name == partial);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.RestoreFromWebDavAsync(game, partial, config, "", _ => { }));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.ExportBackupAsync(game, partial, config, "", true, _cloud));
        Assert.Single(await service.PerformBackupAsync(game, config, "", _ => { }));
        Assert.DoesNotContain(server.Requests, r => r.Method is "GET" or "DELETE");
    }

    [Fact]
    public async Task WebDav_CompletedFallback_SiblingMarkerOnlyWrittenAfterAllFiles()
    {
        var server = new FakeWebDavServer
        {
            Respond = req => Task.FromResult<HttpResponseMessage?>(req.Method.Method == "MOVE"
                ? new HttpResponseMessage(HttpStatusCode.NotImplemented) : null)
        };
        var service = server.CreateBackupService();
        var config = new AppConfig { WebDavUrl = server.Url };
        Assert.Single(await service.PerformBackupAsync(Game("webdav"), config, "", _ => { }));
        var puts = server.Puts.ToList();
        var name = puts.First(p => p.Path.StartsWith("/dav/game/save_")).Path.Split('/')[3];
        Assert.True(BackupName.NeedsCompletion(name));
        Assert.True(BackupName.IsManaged(name));
        var marker = $"/dav/game/complete_{name}";
        Assert.Equal(marker, puts.Last().Path);
        server.Respond = _ => Task.FromResult<HttpResponseMessage?>(
            FakeWebDavServer.Listing($"/dav/game/{name}/", marker));
        Assert.Equal(name, Assert.Single(await service.ListWebDavBackupsOrThrowAsync(Game("webdav"), config, "")).Name);
    }

    [Fact]
    public async Task OneDrive_ClockSkewDoesNotRemoveTheJustPublishedBackup()
    {
        var game = Game("onedrive");
        game.MaxBackups = 1;
        var config = new AppConfig { CloudRoot = _cloud };
        var future = Directory.CreateDirectory(Path.Combine(_cloud, "game", "save_20260101_120000")).FullName;
        File.WriteAllText(Path.Combine(future, "other"), "another PC");
        Directory.SetLastWriteTimeUtc(future, DateTime.UtcNow.AddDays(1));
        var state = new SyncBaselineStore(_root);
        state.Set(game.Name, 1234);
        var result = await new BackupService(baselines: state).RunBackupAsync(game, config, "", _ => { });
        var versions = Directory.GetDirectories(Path.Combine(_cloud, "game"));
        Assert.Equal(2, versions.Length);
        Assert.True(result.NeedsDecision);
        Assert.Equal(1234, state.Get(game.Name));
        var reopened = new BackupService(baselines: new SyncBaselineStore(_root));
        Assert.True(reopened.HistoryChanged(game, config));
        Assert.True((await reopened.PlanSyncAsync(game, config, "")).NeedsManualSync);
        Assert.False(reopened.HasPendingBackup(game, config));
        var guarded = await reopened.RunGuardedBackupAsync(game, config, "", _ => { });
        Assert.Empty(guarded.Succeeded);
        Assert.True(guarded.NeedsDecision);
        Assert.Equal(2, Directory.GetDirectories(Path.Combine(_cloud, "game")).Length);
        Assert.Equal("another PC", File.ReadAllText(Path.Combine(future, "other")));
        Assert.Equal(12, Directory.GetFiles(Assert.Single(versions, v => v != future)).Length);
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("newer")]
    [InlineData("concurrent")]
    [InlineData("unchanged")]
    public async Task WebDav_PrunesOnlyAfterSeeingOwnVersionAndTheSamePredecessor(string mode)
    {
        var server = new FakeWebDavServer();
        var config = new AppConfig { WebDavUrl = server.Url };
        var game = Game("webdav");
        game.MaxBackups = 1;
        const string prior = "/dav/game/save_20000101_000000_mtime1000/";
        const string old = "/dav/game/save_19990101_000000_mtime900/";
        const string concurrent = "/dav/game/save_20020101_000000_mtime2000/";
        const string ahead = "/dav/game/save_20990101_000000_mtime3000/";
        server.Respond = req =>
        {
            if (req.Method.Method != "PROPFIND") return Task.FromResult<HttpResponseMessage?>(null);
            var published = server.Requests.LastOrDefault(r => r.Method == "MOVE")?.Destination;
            var listing = published == null || mode == "stale" ? FakeWebDavServer.Listing(prior, old)
                : mode switch
                {
                    "newer" => FakeWebDavServer.Listing(published, ahead, prior, old),
                    "concurrent" => FakeWebDavServer.Listing(prior, concurrent, published, old),
                    _ => FakeWebDavServer.Listing(prior, published, old)
                };
            return Task.FromResult<HttpResponseMessage?>(listing);
        };
        var state = new SyncBaselineStore(_root);
        state.Set(game.Name, 1000);
        var result = await server.CreateBackupService(baselines: state).RunGuardedBackupAsync(game, config, "", _ => { });
        var deleted = server.Requests.Where(r => r.Method == "DELETE").Select(r => r.Path).ToList();
        if (mode == "unchanged")
        {
            Assert.Equal(new[] { old, prior }, deleted);
            Assert.False(result.HasFailures);
            return;
        }
        Assert.Empty(deleted);
        if (mode != "stale")
        {
            Assert.True(result.NeedsDecision);
            Assert.True(result.HasFailures);
            Assert.Equal(1000, state.Get(game.Name));
            var reopened = server.CreateBackupService(baselines: new SyncBaselineStore(_root));
            Assert.True(reopened.HistoryChanged(game, config));
            server.Requests.Clear();
            Assert.True((await reopened.RunGuardedBackupAsync(game, config, "", _ => { })).NeedsDecision);
            Assert.Empty(server.Requests);
            reopened.RememberSynced(game, 4000);
            Assert.False(reopened.HistoryChanged(game, config));
        }
    }

    [Fact]
    public async Task OneDrive_EqualDirectoryTimes_LatestAndPruningAgreeAndLeaveUnmanagedFoldersAlone()
    {
        var root = Path.Combine(_cloud, "game");
        var stamp = DateTime.UtcNow.AddDays(-5);
        foreach (var name in new[] { "save_20261201_120000", "save_20261201_120000_2", "save_20261201_120000_10",
                     "save_family", "incomplete_notes", "incomplete_save_private" })
        {
            var dir = Path.Combine(root, name);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "slot"), name);
            Directory.SetLastWriteTimeUtc(dir, stamp);
        }
        var service = new BackupService();
        var names = await service.ListOneDriveBackupsAsync(Game("onedrive"), new AppConfig { CloudRoot = _cloud });
        Assert.Equal("save_20261201_120000_10", names[0]);
        await service.CleanupOneDriveBackupsAsync("game", _cloud, 1);
        Assert.Equal(4, Directory.GetDirectories(root).Length);
        Assert.True(Directory.Exists(Path.Combine(root, names[0])));
        Assert.True(Directory.Exists(Path.Combine(root, "save_family")));
        Assert.True(Directory.Exists(Path.Combine(root, "incomplete_notes")));
        Assert.True(Directory.Exists(Path.Combine(root, "incomplete_save_private")));
    }

    [Fact]
    public async Task WebDav_GameCanKeepSavingWhileUploadIsInFlight()
    {
        var uploadStarted = new TaskCompletionSource();
        var releaseUpload = new TaskCompletionSource();
        var server = new FakeWebDavServer
        {
            Respond = async req =>
            {
                if (req.Method.Method == "PUT")
                {
                    uploadStarted.TrySetResult();
                    await releaseUpload.Task;
                }
                return null;
            }
        };
        var backup = server.CreateBackupService()
            .PerformBackupAsync(Game(Constants.MethodWebDav), new AppConfig { WebDavUrl = server.Url }, "", _ => { });
        await uploadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Uploads read a private copy, so the game's own files are free to be rewritten.
        foreach (var file in Directory.GetFiles(_save))
            await File.WriteAllTextAsync(file, "newer progress");

        releaseUpload.SetResult();
        Assert.Equal(new[] { "WebDAV" }, await backup);
    }
}
