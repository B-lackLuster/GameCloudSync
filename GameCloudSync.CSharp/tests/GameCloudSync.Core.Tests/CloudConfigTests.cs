using System.Net;
using GameCloudSync.Core.Models;
using GameCloudSync.Core.Services;

namespace GameCloudSync.Core.Tests;

public sealed class CloudConfigTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"gcs_cfg_{Guid.NewGuid():N}");
    private readonly FakeWebDavServer _server = new();
    private readonly AppConfig _config;
    private string DirectoryPath => Path.Combine(_root, Constants.CloudConfigBackupDir);
    private string Remote => "/dav/" + Uri.EscapeDataString(Constants.CloudConfigBackupDir);
    private const string Valid = """[{"name":"old","save":"D:\\Games\\Saves","max_backups":4}]""";
    private const string Old = "config_20260312_120000.json";
    private const string New = "config_20260312_120001.json";

    public CloudConfigTests()
    {
        Directory.CreateDirectory(DirectoryPath);
        _config = new AppConfig { CloudRoot = _root, Games = [new() { Name = "sample", Save = Path.Combine(_root, "save") }] };
    }

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public async Task RapidBackups_AreDistinctAndPreserveUnmanagedFiles()
    {
        var custom = Path.Combine(DirectoryPath, "config_personal.json");
        File.WriteAllText(custom, "do not delete");
        var service = new CloudConfigService();
        for (var i = 1; i <= 12; i++)
        {
            _config.Games[0].Name = $"game{i}";
            Assert.Equal("OneDrive", Assert.Single(await service.BackupConfigToCloudAsync(_config, "", _ => { })));
        }
        Assert.Equal("do not delete", File.ReadAllText(custom));
        Assert.Equal(Constants.MaxConfigBackups + 1, Directory.GetFiles(DirectoryPath).Length);
        var first = (await service.ListLatestSourcesAsync(_config, ""))[0];
        Assert.Equal("game12", Assert.Single(first.Games).Name);
    }

    [Fact]
    public async Task MissingCloudRoot_IsNeverCreatedByAutomaticConfigBackup()
    {
        _config.CloudRoot = Path.Combine(_root, "disconnected");
        var result = await new CloudConfigService().BackupConfigToCloudAsync(_config, "", _ => { });
        Assert.Empty(result);
        Assert.False(Directory.Exists(_config.CloudRoot));
    }

    [Fact]
    public async Task SaveInsideConfigurationStorage_PreventsConfigWriteOrPruning()
    {
        _config.Games[0].Save = DirectoryPath;
        var result = await new CloudConfigService().BackupConfigToCloudAsync(_config, "", _ => { });
        Assert.Empty(result);
        Assert.Empty(Directory.GetFiles(DirectoryPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CorruptNewest_ShowsNewestReadableVersionAndMarksFallback(bool webDav)
    {
        if (webDav)
        {
            _config.WebDavUrl = _server.Url;
            _server.Respond = req => Task.FromResult<HttpResponseMessage?>(req.Method.Method == "PROPFIND"
                ? FakeWebDavServer.Listing($"{Remote}/{New}", $"{Remote}/{Old}", $"{Remote}/config_personal.json")
                : new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(req.RequestUri!.AbsolutePath.EndsWith(Old) ? Valid : "{") });
        }
        else
        {
            File.WriteAllText(Path.Combine(DirectoryPath, New), "{");
            File.WriteAllText(Path.Combine(DirectoryPath, Old), Valid);
        }
        var result = (await _server.CreateCloudConfigService().ListLatestSourcesAsync(_config, ""))[webDav ? 1 : 0];
        Assert.Equal(Old, result.Filename);
        Assert.Equal("old", Assert.Single(result.Games).Name);
        Assert.NotEqual(Localization.T("Common.Restorable"), result.Status);
        Assert.DoesNotContain(_server.Requests, r => r.Path.EndsWith("personal.json"));
    }

    [Fact]
    public async Task WebDavCleanup_IgnoresUnrelatedFilesAndFolders()
    {
        _config.CloudRoot = "";
        _config.WebDavUrl = _server.Url;
        var entries = Enumerable.Range(1, 12).Select(i => $"{Remote}/config_20260312_1200{i:D2}.json");
        string? uploaded = null;
        _server.Respond = async req =>
        {
            if (req.Method.Method == "PUT") uploaded = req.RequestUri!.AbsolutePath;
            if (req.Method.Method != "PROPFIND") return null;
            await Task.Yield();
            return FakeWebDavServer.Listing([.. entries, uploaded!, $"{Remote}/config_0.json", $"{Remote}/{Old}/"]);
        };
        var result = await _server.CreateCloudConfigService().BackupConfigToCloudAsync(_config, "", _ => { });
        Assert.Equal("WebDAV", Assert.Single(result));
        var deleted = _server.Requests.Where(r => r.Method == "DELETE").ToList();
        Assert.Equal(3, deleted.Count);
        Assert.All(deleted, r => Assert.Matches(@"config_20260312_12000[123]\.json$", r.Path));
    }

    [Fact]
    public async Task WebDavListingWithEncodedSeparator_CannotSelectOrDeleteAnything()
    {
        _config.WebDavUrl = _server.Url;
        _server.Respond = _ => Task.FromResult<HttpResponseMessage?>(FakeWebDavServer.Listing($"{Remote}/config_a%2Ffile.json"));
        var summary = (await _server.CreateCloudConfigService().ListLatestSourcesAsync(_config, ""))[1];
        Assert.Empty(summary.Games);
        Assert.Equal("PROPFIND", Assert.Single(_server.Requests).Method);
    }

    [Fact]
    public async Task RapidWebDavBackups_KeepDistinctNamesAndNeverUploadCredentials()
    {
        _config.CloudRoot = "";
        _config.WebDavUrl = _server.Url;
        _config.WebDavUsername = "isolated-user";
        var service = _server.CreateCloudConfigService();
        var payloads = new List<string>();
        _server.Respond = async req =>
        {
            if (req.Method.Method == "PUT")
                payloads.Add(await req.Content!.ReadAsStringAsync());
            return null;
        };
        for (var i = 0; i < 3; i++)
            Assert.Single(await service.BackupConfigToCloudAsync(_config, "dummy-secret", _ => { }));
        Assert.Equal(3, _server.Puts.Select(p => p.Path).Distinct().Count());
        Assert.Equal(3, payloads.Count);
        foreach (var body in payloads)
        {
            Assert.DoesNotContain("dummy-secret", body);
            Assert.DoesNotContain(_server.Url, body);
            Assert.DoesNotContain("isolated-user", body);
            Assert.Equal("sample", Assert.Single(CloudConfigService.ParseConfigGames(body)).Name);
        }
    }

    [Fact]
    public async Task UnreachableOneDrive_DoesNotHideWebDavOrClaimNoConfig()
    {
        _config.CloudRoot = Path.Combine(_root, "missing");
        _config.WebDavUrl = _server.Url;
        _server.Respond = req => Task.FromResult<HttpResponseMessage?>(req.Method.Method == "PROPFIND"
            ? FakeWebDavServer.Listing($"{Remote}/{Old}")
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Valid) });
        var result = await _server.CreateCloudConfigService().ListLatestSourcesAsync(_config, "");
        Assert.Contains(_config.CloudRoot, result[0].Status);
        Assert.Equal("old", Assert.Single(result[1].Games).Name);
    }

    [Fact]
    public async Task CancelledWrite_DoesNotPublishPartialConfig()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new CloudConfigService().BackupConfigToCloudAsync(_config, "", _ => { }, cancellation.Token));
        Assert.Empty(Directory.GetFiles(DirectoryPath));
    }
}
