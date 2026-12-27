using System.Net;
using GameCloudSync.Core.Models;
using GameCloudSync.Core.Services;

namespace GameCloudSync.Core.Tests;

public sealed class PendingBackupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"gcs_pending_{Guid.NewGuid():N}");
    private readonly FakeWebDavServer _dav = new();
    private readonly AppConfig _config;
    private readonly GameConfig _game;
    private const long Original = 1700000000;
    private string Slot => Path.Combine(_game.Save, "slot");
    private string Versions => Path.Combine(_config.CloudRoot, _game.Name);
    private string PendingFile => Path.Combine(_root, Constants.RetryStateFileName);

    public PendingBackupTests()
    {
        _game = new GameConfig { Name = "demo", Save = Path.Combine(_root, "local"), BackupMethods = ["onedrive", "webdav"] };
        _config = new AppConfig
        {
            CloudRoot = Path.Combine(_root, "cloud"), WebDavUrl = _dav.Url, WebDavUsername = "test-user",
            Games = [_game]
        };
        Directory.CreateDirectory(_game.Save);
        Directory.CreateDirectory(_config.CloudRoot);
        new SyncBaselineStore(_root).Set(_game.Name, Original);
        Save("first", Original + 100);
    }

    private BackupService Reopen() => _dav.CreateBackupService(baselines: new SyncBaselineStore(_root));
    private void Save(string content, long time)
    {
        File.WriteAllText(Slot, content);
        File.SetLastWriteTimeUtc(Slot, DateTimeOffset.FromUnixTimeSeconds(time).UtcDateTime);
    }

    private async Task FailWebDavAsync()
    {
        _dav.Respond = _ => Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var result = await Reopen().RunGuardedBackupAsync(_game, _config, "not-stored", _ => { });
        Assert.Equal("OneDrive", Assert.Single(result.Succeeded));
        Assert.Equal("WebDAV", Assert.Single(result.Failures).Target);
        Assert.True(Reopen().HasPendingBackup(_game, _config));
        Assert.Equal(Original, Reopen().Baselines!.Get(_game.Name));
        _dav.Respond = null;
        _dav.Requests.Clear();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restart_WithoutNewFileEvent_RechecksAndRepairsOnlyMissingVersions(bool newProgress)
    {
        await FailWebDavAsync();
        var json = File.ReadAllText(PendingFile);
        Assert.DoesNotContain("not-stored", json);
        Assert.DoesNotContain(_config.WebDavUsername, json);
        Assert.DoesNotContain(_dav.Url, json);
        Assert.DoesNotContain("first", json);
        if (newProgress) Save("second", Original + 200);

        var service = Reopen();
        var done = new TaskCompletionSource<BackupAttempt>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var monitor = new MonitoringService(service, () => _config, () => "", _ => { },
            quietPeriod: TimeSpan.FromMilliseconds(100));
        monitor.BackupAttempted += a => done.TrySetResult(a);
        Assert.True(monitor.Start());
        var retry = await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(retry.Result.HasFailures, retry.Result.FailureSummary);
        Assert.Equal(newProgress ? 2 : 1, retry.Result.Succeeded.Count);
        Assert.Equal(newProgress ? 2 : 1, Directory.GetDirectories(Versions).Length);
        var final = newProgress ? Original + 200 : Original + 100;
        Assert.Contains(_dav.Requests, r => r.Method == "MOVE" && r.Destination!.EndsWith($"_mtime{final}/"));
        Assert.False(File.Exists(PendingFile));
        Assert.Equal(final, Reopen().Baselines!.Get(_game.Name));
    }

    [Fact]
    public async Task SecondSaveDuringOutage_ContinuesProtectingTheAvailableTarget()
    {
        await FailWebDavAsync();
        Save("second", Original + 200);
        await FailWebDavAsync();
        Assert.Equal(2, Directory.GetDirectories(Versions).Length);
        var resumed = await Reopen().RunGuardedBackupAsync(_game, _config, "", _ => { });
        Assert.Equal("WebDAV", Assert.Single(resumed.Succeeded));
        Assert.False(resumed.HasFailures);
        Assert.False(File.Exists(PendingFile));
        Assert.Equal(Original + 200, Reopen().Baselines!.Get("demo"));
    }

    [Fact]
    public async Task AnotherPcPublishesDuringOutage_RetryStopsBeforeWriting()
    {
        await FailWebDavAsync();
        var other = Path.Combine(Versions, "save_20261102_120000");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "slot"), "other PC");
        Directory.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddDays(1));
        var result = await Reopen().RunGuardedBackupAsync(_game, _config, "", _ => { }, ["WebDAV"]);
        Assert.True(result.NeedsDecision);
        Assert.Empty(result.Succeeded);
        Assert.Empty(_dav.Puts);
        Assert.Equal(Original, Reopen().Baselines!.Get("demo"));
        Assert.Equal("other PC", File.ReadAllText(Path.Combine(other, "slot")));
    }

    [Theory]
    [InlineData("user")]
    [InlineData("url")]
    [InlineData("folder")]
    [InlineData("methods")]
    public async Task DifferentDestinationOrSave_NeverReplaysPendingWork(string edit)
    {
        await FailWebDavAsync();
        switch (edit)
        {
            case "user": _config.WebDavUsername = "other"; break;
            case "url": _config.WebDavUrl += "/other"; break;
            case "folder": _game.Save += "-other"; break;
            case "methods": _game.BackupMethods.Remove("webdav"); break;
        }
        Assert.False(Reopen().HasPendingBackup(_game, _config));
    }

    [Fact]
    public async Task Restore_ClearsPendingUploadSoItCannotOverwriteTheChoice()
    {
        await FailWebDavAsync();
        var version = Path.GetFileName(Assert.Single(Directory.GetDirectories(Versions)));
        Save("progress", Original + 300);
        await Reopen().RestoreFromOneDriveAsync(_game, version, _config, _ => { });
        Assert.False(Reopen().HasPendingBackup(_game, _config));
        Assert.Equal("first", File.ReadAllText(Slot));
    }

    [Fact]
    public void UnreadableRecoveryState_NeverCreatesAnUpload()
    {
        File.WriteAllText(PendingFile, "{broken");
        Assert.False(Reopen().HasPendingBackup(_game, _config));
    }
}
