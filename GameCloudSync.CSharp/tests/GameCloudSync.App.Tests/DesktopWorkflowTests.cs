using System.Net;
using GameCloudSync.App.ViewModels;
using GameCloudSync.Core;
using GameCloudSync.Core.Models;
using GameCloudSync.Core.Services;
using GameCloudSync.Core.Tests;

namespace GameCloudSync.App.Tests;

/// <summary>Use the same commands as the WPF window, with temporary saves and no real accounts.</summary>
public sealed class DesktopWorkflowTests : IDisposable
{
    private const string Backup = "save_20261101_120000";
    private const long Original = 1_700_000_000;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"gcs_desktop_{Guid.NewGuid():N}");
    private readonly FakeWebDavServer _server = new();
    private readonly SyncBaselineStore _state;
    private readonly MainViewModel _vm;
    private readonly GameItemViewModel _item;
    private string Slot => Path.Combine(_root, "save", "slot");
    private string Versions => Path.Combine(_root, "cloud", "game");
    private string Remote => Path.Combine(Versions, Backup, "slot");

    private sealed class InlineContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => d(state);
    }

    public DesktopWorkflowTests()
    {
        var config = new ConfigStore(_root);
        _state = new SyncBaselineStore(_root);
        Directory.CreateDirectory(Path.GetDirectoryName(Slot)!);
        Directory.CreateDirectory(Path.GetDirectoryName(Remote)!);
        Write(Slot, "mine", Original + 100);
        Write(Remote, "theirs", Original + 200);
        _state.Set("game", Original);
        config.Save(new AppConfig
        {
            CloudRoot = Path.Combine(_root, "cloud"), AutoCheckUpdates = false,
            Games = [new GameConfig { Name = "game", Save = Path.GetDirectoryName(Slot)!, MaxBackups = 1 }]
        });
        var service = _server.CreateBackupService(Path.Combine(_root, "snapshots"), _state);
        var monitor = new MonitoringService(service, config.Load, () => "", _ => { });
        _vm = new MainViewModel(config, new SecretStore(_root), service, new CloudConfigService(),
            monitor, new UpdateService(new Version(2, 4, 0)), new InlineContext());
        _vm.Load();
        _item = Assert.Single(_vm.Games);
    }

    private static void Write(string path, string value, long time)
    {
        File.WriteAllText(path, value);
        File.SetLastWriteTimeUtc(path, DateTimeOffset.FromUnixTimeSeconds(time).UtcDateTime);
    }

    public void Dispose()
    {
        _vm.Monitoring.Dispose();
        Directory.Delete(_root, true);
    }

    [Theory]
    [InlineData(ConflictChoice.KeepLocal)]
    [InlineData(ConflictChoice.UseCloud)]
    [InlineData(ConflictChoice.Skip)]
    public async Task StartupConflict_PreservesTheOtherVersionEvenWithRetentionOne(ConflictChoice choice)
    {
        Assert.Equal(1, _vm.Dashboard.ProblemCount);
        SyncConflict? question = null;
        _vm.ResolveConflict = conflict =>
        {
            question = conflict;
            return Task.FromResult(choice);
        };
        await _vm.AutoSyncAllGamesAsync();
        Assert.NotNull(question);
        Assert.Equal(Original + 200, question.CloudMTime);
        Assert.Equal(Original + 100, question.LocalMTime);
        Assert.Equal("theirs", File.ReadAllText(Remote));
        Assert.Equal(choice == ConflictChoice.UseCloud ? "theirs" : "mine", File.ReadAllText(Slot));
        if (choice == ConflictChoice.KeepLocal)
        {
            Assert.Equal(2, Directory.GetDirectories(Versions).Length);
            Assert.Equal(Original + 100, _state.Get("game"));
            Assert.Equal("mine", File.ReadAllText(Path.Combine(Directory.GetDirectories(Versions)
                .Single(p => Path.GetFileName(p) != Backup), "slot")));
        }
        else if (choice == ConflictChoice.UseCloud)
        {
            var snapshot = Assert.Single(_vm.BackupService.ListRestoreSnapshots(_item.Game));
            Assert.Equal("mine", File.ReadAllText(Path.Combine(snapshot.Path, "slot")));
            Assert.Equal(Original + 200, _state.Get("game"));
        }
        else
        {
            Assert.Equal(Original, _state.Get("game"));
            Assert.Single(Directory.GetDirectories(Versions));
            Assert.Empty(_vm.BackupService.ListRestoreSnapshots(_item.Game));
        }
    }

    [Fact]
    public void Import_NoAcceptedGame_DoesNotChangeDefaultsCredentialsOrSyncState()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            webdav_url = "https://example.test",
            webdav_password = "never-store",
            default_max_backups = 1,
            games = new object?[] { null, new { name = "game", save = Path.Combine(_root, "replacement") },
                new { name = "bad", save = Path.Combine(_root, "save", "nested") } }
        });
        var prior = File.ReadAllText(_vm.ConfigStore.ConfigPath);
        var result = _vm.ImportConfig(json, _ => _root, _ => false, _ => throw new Exception("unexpected prompt"));
        Assert.Equal(0, result.Imported);
        Assert.Equal(prior, File.ReadAllText(_vm.ConfigStore.ConfigPath));
        Assert.Equal("", _vm.Config.WebDavUrl);
        Assert.Equal(Constants.DefaultMaxBackups, _vm.Config.DefaultMaxBackups);
        Assert.Equal(Original, _state.Get("game"));
        Assert.Null(_vm.SecretStore.LoadPassword());
        Assert.Same(_item, Assert.Single(_vm.Games));
    }

    [Fact]
    public void Import_ExistingSaveUnderNewCloudTarget_RejectsTheChange()
    {
        var config = System.Text.Json.JsonSerializer.Serialize(new[] { new { name = "other", save = Path.Combine(_root, "other") } });
        var original = _vm.Config.CloudRoot;
        Assert.Throws<InvalidDataException>(() =>
            _vm.ImportConfig(config, _ => Path.GetDirectoryName(Slot), _ => true, _ => true));
        Assert.Equal(original, _vm.Config.CloudRoot);
        Assert.Equal(original, _vm.ConfigStore.Load().CloudRoot);
        Assert.Single(_vm.Games);
    }

    [Fact]
    public void Import_RechecksBatchAndAppliesOnlyConsistentSettings()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            webdav_url = "example.test/dav", webdav_username = "offline", webdav_password = "temporary",
            default_max_backups = 3, default_download_source = "webdav",
            games = new object?[] { null, new { name = "game", save = Path.Combine(_root, "replacement") },
                new { name = "other", save = Path.Combine(_root, "replacement", "nested") },
                new { name = "valid", save = Path.Combine(_root, "sibling") } }
        });
        var result = _vm.ImportConfig(json, _ => null, _ => true, url => url == "https://example.test/dav");
        Assert.Equal(2, result.Imported);
        Assert.Equal(2, _vm.Games.Count);
        var saved = _vm.ConfigStore.Load();
        Assert.Equal(new[] { "game", "valid" }, saved.Games.Select(g => g.Name));
        Assert.Equal(3, saved.DefaultMaxBackups);
        Assert.Equal("webdav", saved.DefaultDownloadSource);
        Assert.Equal("https://example.test/dav", saved.WebDavUrl);
        Assert.Equal("temporary", _vm.SecretStore.LoadPassword());
        Assert.DoesNotContain("temporary", File.ReadAllText(_vm.ConfigStore.ConfigPath));
        Assert.Equal(0, _state.Get("game"));
        Assert.Equal("mine", File.ReadAllText(Slot));
    }

    [Fact]
    public async Task ConfigWriteFailure_DoesNotAddCloudGamesOrReplaceExistingRows()
    {
        var import = System.Text.Json.JsonSerializer.Serialize(new[] { new { name = "game", save = Path.Combine(_root, "other") } });
        Directory.CreateDirectory(_vm.ConfigStore.ConfigPath + ".tmp");
        Assert.ThrowsAny<UnauthorizedAccessException>(() => _vm.ImportConfig(import, _ => null, _ => true, _ => false));
        await Assert.ThrowsAnyAsync<UnauthorizedAccessException>(() => _vm.MergeCloudConfigAsync("OneDrive", "config.json",
            [new() { Name = "new", Save = Path.Combine(_root, "new") }]));
        Assert.Same(_item, Assert.Single(_vm.Games));
        Assert.Same(_item.Game, Assert.Single(_vm.Config.Games));
        Assert.Equal(Original, _state.Get("game"));
        Assert.Equal(Path.Combine(_root, "save"), _vm.ConfigStore.Load().Games.Single().Save);
    }

    [Fact]
    public async Task CloudMerge_RejectsNestedSavesAgainstLocalGamesAndEarlierRows()
    {
        var count = await _vm.MergeCloudConfigAsync("OneDrive", "config.json", [
            new() { Name = "nested", Save = Path.Combine(_root, "save", "profile") },
            new() { Name = "new", Save = Path.Combine(_root, "another") },
            new() { Name = "second", Save = Path.Combine(_root, "another", "slot") },
            new() { Name = "inCloud", Save = Path.Combine(Versions, "save") }
        ]);
        Assert.Equal(1, count);
        Assert.Equal(new[] { "game", "new" }, new ConfigStore(_root).Load().Games.Select(g => g.Name));
        Assert.Equal("mine", File.ReadAllText(Slot));
    }

    [Theory]
    [InlineData(ConflictChoice.UseCloud)]
    [InlineData(ConflictChoice.KeepLocal)]
    public async Task SaveChangedDuringPrompt_NeitherSideIsReplaced(ConflictChoice choice)
    {
        _vm.ResolveConflict = _ =>
        {
            Write(Slot, "new progress", Original + 300);
            return Task.FromResult(choice);
        };
        await _vm.AutoSyncAllGamesAsync();
        Assert.Equal("new progress", File.ReadAllText(Slot));
        Assert.Equal("theirs", File.ReadAllText(Remote));
        Assert.Single(Directory.GetDirectories(Versions));
        Assert.Equal(Original, _state.Get("game"));
    }

    [Theory]
    [InlineData(ConflictChoice.UseCloud)]
    [InlineData(ConflictChoice.KeepLocal)]
    public async Task ConflictPrompt_RejectsChangedContentEvenWithUnchangedMetadata(ConflictChoice choice)
    {
        _vm.ResolveConflict = _ =>
        {
            Write(Slot, "next", Original + 100);
            return Task.FromResult(choice);
        };
        await _vm.AutoSyncAllGamesAsync();
        Assert.Equal("next", File.ReadAllText(Slot));
        Assert.Equal("theirs", File.ReadAllText(Remote));
        Assert.Equal(Original, _state.Get("game"));
        Assert.Single(Directory.GetDirectories(Versions));
    }

    [Fact]
    public async Task BatchRestore_CapturesContentBeforeConfirmation()
    {
        _state.Set("game", Original + 100);
        var plan = await _vm.BackupService.PlanSyncAsync(_item.Game, _vm.Config, "", reviewRestore: true);
        Write(Slot, "next", Original + 100);
        var result = await _vm.RestoreManyAsync([(_item, plan)]);
        Assert.Single(result.Failed);
        Assert.Equal(0, result.Restored);
        Assert.Equal("next", File.ReadAllText(Slot));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BatchRestore_RejectsConflictAndRechecksPendingChanges(bool conflict)
    {
        if (!conflict) _state.Set("game", Original + 100);
        var plan = await _vm.BackupService.PlanSyncAsync(_item.Game, _vm.Config, "");
        Assert.Equal(!conflict, plan.CanRestoreInBatch);
        if (!conflict) Write(Slot, "after confirmation", Original + 150);
        var result = await _vm.RestoreManyAsync([(_item, plan)]);
        Assert.Equal(0, result.Restored);
        Assert.Single(result.Failed);
        Assert.Equal(conflict ? "mine" : "after confirmation", File.ReadAllText(Slot));
        Assert.True(_vm.CanAct);
    }

    [Fact]
    public void RetryDisplay_TracksSchedulePauseAndSuccess()
    {
        _item.SetLastFailure("offline", TimeSpan.FromMinutes(2), canRetry: true);
        Assert.True(_item.CanRetry);
        Assert.Contains(":", _item.RetryText);
        _item.Game.Paused = true;
        Assert.False(_item.CanRetry);
        _item.Game.Paused = false;
        _item.SetLastFailure(null);
        Assert.False(_item.CanRetry);
        Assert.Empty(_item.RetryText);
        Assert.False(_item.HasFailure);
    }

    [Fact]
    public async Task HistoryRollback_SurvivesRestartAndDoesNotReplaceEitherSideUntilManualUpload()
    {
        const string history = "save_20260101_101010";
        var old = Directory.CreateDirectory(Path.Combine(Versions, history)).FullName;
        Write(Path.Combine(old, "slot"), "chapter 1", Original - 100);
        Directory.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-1));
        var review = await _vm.ReviewRestoreAsync(_item, new("OneDrive", Constants.MethodOneDrive, old));
        Assert.True(await _vm.RestoreFromHistoryAsync(_item, history, false, review!));
        Assert.Equal("chapter 1", File.ReadAllText(Slot));
        var restarted = _server.CreateBackupService(Path.Combine(_root, "snapshots"), new SyncBaselineStore(_root));
        var plan = await restarted.PlanSyncAsync(_item.Game, _vm.Config, "");
        Assert.False(plan.CanRestoreInBatch);
        Assert.Equal(SyncStatusKind.Conflict, _item.Status.Kind);
        var prompts = 0;
        _vm.ResolveConflict = _ => { prompts++; return Task.FromResult(ConflictChoice.UseCloud); };
        await _vm.AutoSyncAllGamesAsync();
        Assert.Equal(0, prompts);
        Assert.Equal("chapter 1", File.ReadAllText(Slot));
        Write(Slot, "chapter 2", Original + 500);
        var automatic = await restarted.RunGuardedBackupAsync(_item.Game, _vm.Config, "", _ => { });
        Assert.True(automatic.NeedsDecision);
        Assert.Equal("theirs", File.ReadAllText(Remote));
        Assert.Empty((await _vm.ForceBackupAsync([_item])).Failures);
        Assert.Equal(SyncStatusKind.Synced, _item.Status.Kind);
        Assert.Equal("theirs", File.ReadAllText(Remote));
        Assert.Equal("chapter 2", File.ReadAllText(Slot));
    }

    [Fact]
    public async Task UndoFromSnapshot_PreventsSilentRedownloadUntilManualDownload()
    {
        var source = Assert.Single(await _vm.CollectRestoreSourcesAsync(_item));
        await _vm.RestoreFromSourceAsync(_item, source, (await _vm.ReviewRestoreAsync(_item, source))!);
        var snapshot = Assert.Single(_vm.BackupService.ListRestoreSnapshots(_item.Game));
        var rollback = await _vm.ReviewRestoreAsync(_item, new("", RestoreReview.Snapshot, snapshot.Path));
        await _vm.RestoreFromSnapshotAsync(_item, snapshot.Path, rollback!);
        await _vm.AutoSyncAllGamesAsync();
        Assert.Equal("mine", File.ReadAllText(Slot));
        Assert.False((await _vm.BackupService.PlanSyncAsync(_item.Game, _vm.Config, "")).CanRestoreInBatch);
        await _vm.RestoreFromSourceAsync(_item, source, (await _vm.ReviewRestoreAsync(_item, source))!);
        Assert.Equal("theirs", File.ReadAllText(Slot));
        Assert.Equal(SyncStatusKind.Synced, _item.Status.Kind);
    }

    [Fact]
    public async Task FailedHistoryRestore_DoesNotDisableAutomaticSync()
    {
        _state.Set("game", Original + 100);
        var missing = Directory.CreateDirectory(Path.Combine(Versions, "save_missing")).FullName;
        var review = await _vm.ReviewRestoreAsync(_item, new("OneDrive", Constants.MethodOneDrive, missing));
        Directory.Delete(missing);
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
            _vm.RestoreFromHistoryAsync(_item, "save_missing", false, review!));
        await _vm.AutoSyncAllGamesAsync();
        Assert.Equal("theirs", File.ReadAllText(Slot));
    }

    [Fact]
    public async Task ManualDownload_RejectsChangedSourceWithSameTimeAndLength()
    {
        var source = Assert.Single(await _vm.CollectRestoreSourcesAsync(_item));
        var review = await _vm.ReviewRestoreAsync(_item, source);
        Write(Remote, "edited", Original + 200);
        await Assert.ThrowsAsync<IOException>(() => _vm.RestoreFromSourceAsync(_item, source, review!));
        Assert.Equal("mine", File.ReadAllText(Slot));
        Assert.Empty(_vm.BackupService.ListRestoreSnapshots(_item.Game));
        Assert.True(_vm.CanAct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistoryOrMainPrompt_RejectsAChangedLocalFile(bool history)
    {
        var source = Assert.Single(await _vm.CollectRestoreSourcesAsync(_item));
        var review = await _vm.ReviewRestoreAsync(_item, source);
        Write(Slot, "new!", Original + 100);
        await Assert.ThrowsAsync<IOException>(() => history
            ? _vm.RestoreFromHistoryAsync(_item, Backup, false, review!)
            : _vm.RestoreFromSourceAsync(_item, source, review!));
        Assert.Equal("new!", File.ReadAllText(Slot));
        Assert.Equal("theirs", File.ReadAllText(Remote));
        Assert.False(_state.NeedsManualSync("game"));
        Assert.True(_vm.CanAct);
    }

    [Fact]
    public async Task HistoryDownload_PreservesEarlierExportAndSource()
    {
        var entries = await _vm.GetOneDriveHistoryAsync(_item, default);
        var name = Assert.Single(entries).Name;
        var first = await _vm.DownloadBackupAsync(_item, name, false, _root, default);
        File.WriteAllText(Path.Combine(first, "slot"), "edited export");
        var second = await _vm.DownloadBackupAsync(_item, name, false, _root, default);
        Assert.NotEqual(first, second);
        Assert.Equal("edited export", File.ReadAllText(Path.Combine(first, "slot")));
        Assert.Equal("theirs", File.ReadAllText(Path.Combine(second, "slot")));
        Assert.Equal("theirs", File.ReadAllText(Remote));
        Assert.Equal("mine", File.ReadAllText(Slot));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(500)]
    public async Task StartupAndManualLookup_UnreadableServerIsNotAnEmptyServer(int code)
    {
        _vm.Config.WebDavUrl = _server.Url;
        _item.Game.BackupMethods = [Constants.MethodWebDav];
        _server.Respond = _ => Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage((HttpStatusCode)code));
        await _vm.AutoSyncAllGamesAsync();
        await Assert.ThrowsAsync<HttpRequestException>(() => _vm.CollectRestoreSourcesAsync(_item));
        Assert.All(_server.Requests, request => Assert.Equal("PROPFIND", request.Method));
        Assert.Equal(Original, _state.Get("game"));
        Assert.Equal("mine", File.ReadAllText(Slot));
        Assert.Equal(SyncStatusKind.Error, _item.Status.Kind);
    }

    [Fact]
    public async Task NewGameWithExistingNewerCloudBackup_DoesNotOverwriteIt()
    {
        _state.Remove("game");
        await _vm.BackupNewGameAsync(_item.Game);
        Assert.True(_item.HasFailure);
        Assert.Equal("theirs", File.ReadAllText(Remote));
        Assert.Single(Directory.GetDirectories(Versions));
        Assert.Equal(0, _state.Get("game"));
    }

    [Fact]
    public async Task StartupLegacyWebDavVersion_NoSaveTimeMeansNoAutomaticWrite()
    {
        _vm.Config.WebDavUrl = _server.Url;
        _item.Game.BackupMethods = [Constants.MethodWebDav];
        _server.Respond = _ => Task.FromResult<HttpResponseMessage?>(
            FakeWebDavServer.Listing($"/dav/game/{Backup}/"));
        await _vm.AutoSyncAllGamesAsync();
        Assert.All(_server.Requests, r => Assert.Equal("PROPFIND", r.Method));
        Assert.Equal(SyncStatusKind.Error, _item.Status.Kind);
        Assert.Equal("mine", File.ReadAllText(Slot));
        Assert.Equal(Original, _state.Get("game"));
    }

    [Fact]
    public async Task DifferentCloudVersions_RequireManualChoiceEvenWithPreferredSource()
    {
        _vm.Config.DefaultDownloadSource = Constants.MethodOneDrive;
        _vm.Config.WebDavUrl = _server.Url;
        _item.Game.BackupMethods.Add(Constants.MethodWebDav);
        _server.Respond = _ => Task.FromResult<HttpResponseMessage?>(
            FakeWebDavServer.Listing($"/dav/game/{Backup}_mtime{Original + 400}/"));
        var questions = 0;
        _vm.ResolveConflict = _ => { questions++; return Task.FromResult(ConflictChoice.UseCloud); };
        await _vm.AutoSyncAllGamesAsync();
        await _vm.RefreshGamesAsync();
        await _vm.BackupNewGameAsync(_item.Game);
        Assert.Equal(0, questions);
        Assert.Equal(SyncStatusKind.Conflict, _item.Status.Kind);
        Assert.Equal("mine", File.ReadAllText(Slot));
        Assert.Equal("theirs", File.ReadAllText(Remote));
        Assert.All(_server.Requests, request => Assert.Equal("PROPFIND", request.Method));
    }
}
