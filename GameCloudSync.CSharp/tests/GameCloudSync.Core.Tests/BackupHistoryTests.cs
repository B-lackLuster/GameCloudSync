using System.Net;
using GameCloudSync.Core.Models;
using GameCloudSync.Core.Services;

namespace GameCloudSync.Core.Tests;

public sealed class BackupHistoryTests : IDisposable
{
    private const string Version = "save_20261201_101010";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"gcs_export_{Guid.NewGuid():N}");
    private readonly FakeWebDavServer _dav = new();
    private readonly AppConfig _config;
    private readonly GameConfig _game;
    private readonly BackupService _service;
    private string DownloadDir => Path.Combine(_root, "downloads");
    private string BackupDir => Path.Combine(_config.CloudRoot, _game.Name, Version);

    public BackupHistoryTests()
    {
        _config = new AppConfig { CloudRoot = Path.Combine(_root, "cloud"), WebDavUrl = _dav.Url };
        _game = new GameConfig { Save = Path.Combine(_root, "save"), Name = "game" };
        _config.Games.Add(_game);
        _service = _dav.CreateBackupService();
        Directory.CreateDirectory(_game.Save);
        Directory.CreateDirectory(BackupDir);
        Directory.CreateDirectory(DownloadDir);
        File.WriteAllText(Path.Combine(BackupDir, "slot"), "cloud");
        _dav.Respond = req => Task.FromResult<HttpResponseMessage?>(req.Method.Method == "PROPFIND"
            ? FakeWebDavServer.Listing($"/dav/game/{Version}/slot")
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("cloud") });
    }

    public void Dispose() => Directory.Delete(_root, true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Download_PreservesBothExistingFolderAndFile(bool webDav)
    {
        var first = Path.Combine(DownloadDir, Version);
        Directory.CreateDirectory(first);
        File.WriteAllText(Path.Combine(first, "slot"), "original");
        File.WriteAllText(first + " (2)", "keep");
        var path = await _service.ExportBackupAsync(_game, Version, _config, "", webDav, DownloadDir);
        Assert.Equal(first + " (3)", path);
        Assert.Equal("cloud", File.ReadAllText(Path.Combine(path, "slot")));
        Assert.Equal("original", File.ReadAllText(Path.Combine(first, "slot")));
        Assert.Equal("keep", File.ReadAllText(first + " (2)"));
        Assert.Empty(Directory.GetDirectories(DownloadDir, ".gcs-*"));
    }

    [Fact]
    public async Task Download_ToBackupOrSaveFolder_BlockedBeforeCopy()
    {
        foreach (var target in new[] { _game.Save, BackupDir, Path.GetDirectoryName(BackupDir)! })
            await Assert.ThrowsAsync<IOException>(() =>
                _service.ExportBackupAsync(_game, Version, _config, "", false, target));
        Assert.Equal("cloud", File.ReadAllText(Path.Combine(BackupDir, "slot")));
        Assert.Empty(Directory.GetDirectories(BackupDir));
    }

    [Theory]
    [InlineData("save_../slot")]
    [InlineData("save_folder\\child")]
    [InlineData("save_folder.")]
    [InlineData("save_test ")]
    [InlineData("..")]
    public async Task InvalidFolder_NeitherDownloadedNorDeleted(string name)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _service.ExportBackupAsync(_game, name, _config, "", true, DownloadDir));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _service.DeleteBackupAsync(_game, name, _config, "", true));
        Assert.Empty(_dav.Requests);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("cancel")]
    [InlineData("broken")]
    public async Task FailedDownload_DiscardsStagingOnly(string reason)
    {
        using var cancel = new CancellationTokenSource();
        _dav.Respond = req =>
        {
            if (req.Method.Method == "PROPFIND")
                return Task.FromResult<HttpResponseMessage?>(reason == "empty" ? FakeWebDavServer.Listing()
                    : FakeWebDavServer.Listing($"/dav/game/{Version}/ok", $"/dav/game/{Version}/bad"));
            if (reason == "cancel") cancel.Cancel();
            return Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(
                req.RequestUri!.AbsolutePath.EndsWith("bad") ? HttpStatusCode.Forbidden : HttpStatusCode.OK));
        };
        var previous = Path.Combine(DownloadDir, Version);
        Directory.CreateDirectory(previous);
        File.WriteAllText(Path.Combine(previous, "old"), "old");
        var task = _service.ExportBackupAsync(_game, Version, _config, "", true, DownloadDir, cancel.Token);
        if (reason == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        else if (reason == "empty") await Assert.ThrowsAsync<InvalidDataException>(() => task);
        else await Assert.ThrowsAsync<WebDavException>(() => task);
        Assert.Equal(previous, Assert.Single(Directory.GetDirectories(DownloadDir)));
        Assert.Equal("old", File.ReadAllText(Path.Combine(previous, "old")));
    }

    [Fact]
    public async Task ServerRefusesDelete_NoFalseSuccess()
    {
        _dav.Respond = _ => Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.Forbidden));
        await Assert.ThrowsAsync<IOException>(() => _service.DeleteBackupAsync(_game, Version, _config, "", true));
        Assert.Equal($"/dav/game/{Version}/", Assert.Single(_dav.Requests).Path);
    }

    [Fact]
    public async Task BackupInsideAnotherSave_IsNeverDeleted()
    {
        _config.Games.Add(new() { Name = "other", Save = _config.CloudRoot });
        await Assert.ThrowsAsync<IOException>(() => _service.DeleteBackupAsync(_game, Version, _config, "", false));
        Assert.Equal("cloud", File.ReadAllText(Path.Combine(BackupDir, "slot")));
    }

    [Fact]
    public async Task ExportIntoAnotherGamesBackup_IsBlocked()
    {
        _config.Games.Add(new() { Name = "other", Save = Path.Combine(_root, "profile") });
        var other = Directory.CreateDirectory(Path.Combine(_config.CloudRoot, "other", Version));
        await Assert.ThrowsAsync<IOException>(() =>
            _service.ExportBackupAsync(_game, Version, _config, "", true, other.FullName));
        Assert.Empty(other.GetFileSystemInfos());
        Assert.Empty(_dav.Requests);
    }

    [Fact]
    public async Task BackupContainingAnotherSave_IsNeverDeleted()
    {
        _config.Games.Add(new GameConfig { Name = "other", Save = Path.Combine(BackupDir, "nested") });
        await Assert.ThrowsAsync<IOException>(() => _service.DeleteBackupAsync(_game, Version, _config, "", false));
        Assert.True(Directory.Exists(BackupDir));
    }
}
