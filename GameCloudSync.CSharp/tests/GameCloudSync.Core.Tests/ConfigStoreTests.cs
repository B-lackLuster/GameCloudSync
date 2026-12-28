using System.Text;
using GameCloudSync.Core.Models;
using GameCloudSync.Core.Services;

namespace GameCloudSync.Core.Tests;

public class ConfigStoreTests : IDisposable
{
    private readonly string _dir;

    public ConfigStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"gcs_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch
        {
            // ignore
        }
    }

    [Fact]
    public void Save_Then_Load_RoundTrips()
    {
        var store = new ConfigStore(_dir);
        var config = new AppConfig
        {
            CloudRoot = @"C:\Users\me\OneDrive\GameCloud",
            WebDavUrl = "https://example.com/dav",
            WebDavUsername = "testuser",
            DebugWebDavLog = true,
            DefaultDownloadSource = Constants.MethodWebDav,
            Games = new List<GameConfig>
            {
                new()
                {
                    Name = "艾尔登法环",
                    Save = @"D:\Saves\EldenRing",
                    BackupMethods = new List<string> { Constants.MethodOneDrive, Constants.MethodWebDav },
                    MaxBackups = 5
                }
            }
        };

        store.Save(config);
        var loaded = store.Load();

        Assert.Equal(config.CloudRoot, loaded.CloudRoot);
        Assert.Equal(config.WebDavUrl, loaded.WebDavUrl);
        Assert.Equal(config.WebDavUsername, loaded.WebDavUsername);
        Assert.True(loaded.DebugWebDavLog);
        Assert.Equal(Constants.MethodWebDav, loaded.DefaultDownloadSource);
        Assert.Single(loaded.Games);
        Assert.Equal("艾尔登法环", loaded.Games[0].Name);
        Assert.Equal(5, loaded.Games[0].MaxBackups);
        Assert.Equal(2, loaded.Games[0].BackupMethods.Count);
    }

    [Fact]
    public void Load_LegacyPlainList_WrapsIntoConfig()
    {
        var json = """
            [
              { "name": "Game A", "save": "C:\\Saves\\A" }
            ]
            """;
        File.WriteAllText(Path.Combine(_dir, Constants.ConfigFileName), json, new UTF8Encoding(false));

        var config = new ConfigStore(_dir).Load();

        Assert.Single(config.Games);
        Assert.Equal("Game A", config.Games[0].Name);
        Assert.Contains(Constants.MethodOneDrive, config.Games[0].BackupMethods);
    }

    [Fact]
    public void Load_CorruptedFile_FallsBackToDefaults()
    {
        File.WriteAllText(Path.Combine(_dir, Constants.ConfigFileName), "{ not json", new UTF8Encoding(false));
        var store = new ConfigStore(_dir);
        var config = store.Load();
        Assert.Empty(config.Games);
        Assert.Equal("", config.CloudRoot);
        // The broken file is kept for manual recovery instead of being overwritten later.
        Assert.False(store.RecoveredFromBackup);
        Assert.Equal("{ not json", File.ReadAllText(store.CorruptConfigPath!));
    }

    [Fact]
    public void Load_CorruptedFile_RecoversLastSavedConfig()
    {
        var store = new ConfigStore(_dir);
        store.Save(new AppConfig { Games = { new GameConfig { Name = "A", Save = @"C:\A" } } });
        store.Save(new AppConfig { Games = { new GameConfig { Name = "A", Save = @"C:\A" }, new GameConfig { Name = "B", Save = @"C:\B" } } });
        File.WriteAllText(store.ConfigPath, """{ "games": [ { "name": "A", }, ] """, new UTF8Encoding(false));

        var reloaded = new ConfigStore(_dir);
        var config = reloaded.Load();

        Assert.True(reloaded.RecoveredFromBackup);
        Assert.Equal(new[] { "A", "B" }, config.Games.Select(g => g.Name));
        Assert.Equal(2, new ConfigStore(_dir).Load().Games.Count);
        Assert.Contains("\"name\": \"A\", }", File.ReadAllText(reloaded.CorruptConfigPath!));
    }

    [Fact]
    public void Load_LockedFile_IsNotMistakenForCorruption()
    {
        var store = new ConfigStore(_dir);
        store.Save(new AppConfig { Games = { new GameConfig { Name = "A", Save = @"C:\A" } } });

        using (new FileStream(store.ConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => store.Load());
        }

        Assert.Null(store.CorruptConfigPath);
        Assert.Single(store.Load().Games);
    }

    [Fact]
    public void LockedConfig_RestoresEncryptedCredentialExactly()
    {
        var store = new ConfigStore(_dir);
        var credentials = new SecretStore(_dir);
        var config = new AppConfig { WebDavUrl = "https://old.test" };
        store.Save(config, credentials, "test-old");
        var before = File.ReadAllBytes(Path.Combine(_dir, Constants.CredFileName));
        config.WebDavUrl = "https://new.test";
        using (File.Open(store.ConfigPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var error = Record.Exception(() => store.Save(config, credentials, "test-new"));
            Assert.True(error is IOException or UnauthorizedAccessException);
        }
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(_dir, Constants.CredFileName)));
        Assert.Equal("test-old", credentials.LoadPassword());
        Assert.Equal("https://old.test", store.Load().WebDavUrl);
        Assert.DoesNotContain("test-old", File.ReadAllText(store.BackupPath));
        Assert.False(File.Exists(store.ConfigPath + ".tmp"));
    }

    [Fact]
    public void CredentialWriteFailure_DoesNotCommitNewConfig()
    {
        var store = new ConfigStore(_dir);
        var credentials = new SecretStore(_dir);
        store.Save(new() { DefaultMaxBackups = 8 });
        Directory.CreateDirectory(Path.Combine(_dir, Constants.CredFileName + ".tmp"));
        Assert.ThrowsAny<IOException>(() =>
            store.Save(new() { DefaultMaxBackups = 1 }, credentials, "test-pass"));
        Assert.Equal(8, store.Load().DefaultMaxBackups);
        Assert.Null(credentials.LoadPassword());
    }

    [Fact]
    public void LegacyMigration_FailureKeepsOriginalUntilSuccessfulRetry()
    {
        var store = new ConfigStore(_dir);
        var credentials = new SecretStore(_dir);
        const string original = """{"webdav_password":"dummy-only","games":[],"other_option":"keep"}""";
        File.WriteAllText(store.ConfigPath, original);
        var obstacle = Directory.CreateDirectory(Path.Combine(_dir, Constants.CredFileName + ".tmp"));
        Assert.ThrowsAny<IOException>(() => store.MigrateLegacyPassword(credentials));
        Assert.Equal(original, File.ReadAllText(store.ConfigPath));
        obstacle.Delete();
        store.MigrateLegacyPassword(credentials);
        Assert.Equal("dummy-only", credentials.LoadPassword());
        Assert.Contains("other_option", File.ReadAllText(store.ConfigPath));
        Assert.DoesNotContain("dummy-only", File.ReadAllText(store.ConfigPath));
        Assert.DoesNotContain("dummy-only", File.ReadAllText(store.BackupPath));
        store.MigrateLegacyPassword(credentials);
        Assert.Equal("dummy-only", credentials.LoadPassword());
    }

    [Fact]
    public void LegacyMigration_KeepsAlreadySavedPasswordAndRemovesPlaintext()
    {
        var store = new ConfigStore(_dir);
        var credentials = new SecretStore(_dir);
        Assert.True(credentials.SavePassword("already-stored"));
        File.WriteAllText(store.ConfigPath, """{"webdav_password":"outdated","games":[]}""");
        store.MigrateLegacyPassword(credentials);
        Assert.Equal("already-stored", credentials.LoadPassword());
        Assert.DoesNotContain("webdav_password", File.ReadAllText(store.ConfigPath));
    }

    [Fact]
    public void Load_NullGameEntry_IsDroppedNotFatal()
    {
        File.WriteAllText(Path.Combine(_dir, Constants.ConfigFileName),
            """{ "games": [ null, { "name": "A", "save": "C:\\A" } ] }""", new UTF8Encoding(false));
        var store = new ConfigStore(_dir);

        Assert.Equal("A", Assert.Single(store.Load().Games).Name);
        Assert.Null(store.CorruptConfigPath);
    }
}
