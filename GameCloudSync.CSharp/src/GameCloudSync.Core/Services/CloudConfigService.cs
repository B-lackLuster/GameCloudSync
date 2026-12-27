using System.Text.Encodings.Web;
using System.Text.Json;
using System.Globalization;
using GameCloudSync.Core.Models;
using GameCloudSync.Core.Util;

namespace GameCloudSync.Core.Services;

/// <summary>
/// Backs up / restores / merges the game configuration through the cloud
/// (OneDrive local folder + WebDAV), keeping at most MAX_CONFIG_BACKUPS copies.
/// </summary>
public sealed class CloudConfigService
{
    private readonly Func<string, string, WebDavClient> _webDavFactory;
    private readonly object _nameLock = new();
    private DateTime _lastStamp;

    private string NextFilename()
    {
        lock (_nameLock)
        {
            var now = DateTime.Now;
            _lastStamp = now > _lastStamp ? now : _lastStamp.AddTicks(1);
            return "config_" + _lastStamp.ToString("yyyyMMdd_HHmmss_fffffff", CultureInfo.InvariantCulture) +
                $"_{Guid.NewGuid():N}.json";
        }
    }

    // Only generated names belong to automatic retention. Legacy clients used whole seconds.
    private static bool IsVersion(string? name)
    {
        if (name == null || !name.StartsWith("config_", StringComparison.Ordinal) ||
            !name.EndsWith(".json", StringComparison.Ordinal)) return false;
        var stamp = name[7..^5];
        if (stamp.Length == 15) return BackupName.ToDateTime(stamp) != null;
        return stamp.Length == 56 && stamp[23] == '_' && Guid.TryParseExact(stamp[24..], "N", out _) &&
            DateTime.TryParseExact(stamp[..23], "yyyyMMdd_HHmmss_fffffff", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _);
    }

    private static async Task<string[]> RemoteVersionsAsync(WebDavClient wc, CancellationToken ct)
    {
        var items = await wc.ListChildrenAsync(Constants.CloudConfigBackupDir, ct);
        return items.Where(i => !i.Href.EndsWith('/') && IsVersion(i.Name))
            .Select(i => i.Name).Distinct(StringComparer.Ordinal).OrderDescending(StringComparer.Ordinal).ToArray();
    }

    public CloudConfigService(Func<string, string, WebDavClient>? webDavFactory = null)
    {
        _webDavFactory = webDavFactory ?? ((url, password) => new WebDavClient(url, "", password));
    }

    public async Task<List<string>> BackupConfigToCloudAsync(
        AppConfig config,
        string webDavPassword,
        Action<string> log,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (config.Games.Count == 0)
            return new List<string>();

        var backupName = NextFilename();
        var payload = config.Games.Select(g => new
        {
            name = g.Name,
            save = g.Save,
            paused = g.Paused,
            backup_methods = g.BackupMethods,
            max_backups = g.MaxBackups
        }).ToList();
        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });

        var okTargets = new List<string>();

        // OneDrive
        if (!string.IsNullOrEmpty(config.CloudRoot))
        {
            try
            {
                if (!Path.IsPathFullyQualified(config.CloudRoot) || !Directory.Exists(config.CloudRoot))
                    throw new IOException(Localization.T("Err.OneDriveRootMissing", config.CloudRoot));
                var cfDir = Path.Combine(config.CloudRoot, Constants.CloudConfigBackupDir);
                if (SavePathPolicy.FindOverlappingGame(cfDir, config.Games) is { } other)
                    throw new IOException(Localization.T("SavePath.OtherBackups", other.Name));
                Directory.CreateDirectory(cfDir);
                var staging = Path.Combine(cfDir, $".gcs-config-{Guid.NewGuid():N}.tmp");
                try
                {
                    await File.WriteAllTextAsync(staging, json, ct);
                    ct.ThrowIfCancellationRequested();
                    File.Move(staging, Path.Combine(cfDir, backupName));
                }
                finally
                {
                    try { File.Delete(staging); } catch (IOException) { }
                }
                okTargets.Add("OneDrive");
                var existing = Directory.EnumerateFiles(cfDir, "config_*.json")
                    .Where(f => IsVersion(Path.GetFileName(f)))
                    .OrderDescending(StringComparer.Ordinal)
                    .ToList();
                foreach (var old in existing.Skip(Constants.MaxConfigBackups))
                {
                    ct.ThrowIfCancellationRequested();
                    if (Path.GetFileName(old) == backupName) continue;
                    try
                    {
                        File.Delete(old);
                    }
                    catch (Exception ex)
                    {
                        log(Localization.T("Log.CfgOneDriveCleanFail", old, ex.Message));
                    }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log(Localization.T("Log.CfgOneDriveWriteFail", ex.Message));
            }
        }

        // WebDAV
        if (!string.IsNullOrEmpty(config.WebDavUrl))
        {
            try
            {
                using var wc = _webDavFactory(config.WebDavUrl, webDavPassword);
                var tmpDir = Path.Combine(Path.GetTempPath(), $"gcs_{Guid.NewGuid():N}");
                Directory.CreateDirectory(tmpDir);
                try
                {
                    var tmpFile = Path.Combine(tmpDir, backupName);
                    await File.WriteAllTextAsync(tmpFile, json, ct);
                    if (!await wc.MkColAsync(Constants.CloudConfigBackupDir, ct))
                    {
                        log(Localization.T("Log.CfgWebDavMkcolFail", Constants.CloudConfigBackupDir));
                    }
                    else if (await wc.PutFileAsync(tmpFile, $"{Constants.CloudConfigBackupDir}/{backupName}", ct))
                    {
                        okTargets.Add("WebDAV");
                        var cfFiles = await RemoteVersionsAsync(wc, ct);
                        foreach (var oldName in cfFiles.Skip(Constants.MaxConfigBackups))
                        {
                            if (oldName == backupName) continue;
                            try
                            {
                                if (!await wc.DeletePathAsync($"{Constants.CloudConfigBackupDir}/{oldName}", ct))
                                    throw new IOException(Localization.T("Hist.DeleteFailed", oldName));
                            }
                            catch (Exception ex) when (!ct.IsCancellationRequested)
                            {
                                log(Localization.T("Log.CfgWebDavCleanFail", oldName, ex.Message));
                            }
                        }
                    }
                    else
                    {
                        log(Localization.T("Log.CfgWebDavUploadFail", backupName));
                    }
                }
                finally
                {
                    FileUtil.DeleteDirectorySafe(tmpDir);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log(Localization.T("Log.CfgWebDavError", ex.Message));
            }
        }

        if (okTargets.Count > 0)
            log(Localization.T("Log.CfgBackedUp", string.Join(", ", okTargets)));
        return okTargets;
    }

    public async Task<List<CloudConfigSummary>> ListLatestSourcesAsync(
        AppConfig config,
        string webDavPassword,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var oneDrive = await LoadOneDriveLatestAsync(config, ct);
        var webDav = await LoadWebDavLatestAsync(config, webDavPassword, ct);
        return new List<CloudConfigSummary> { oneDrive, webDav };
    }

    public async Task<CloudConfigSummary> LoadOneDriveLatestAsync(AppConfig config, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(config.CloudRoot))
            return new CloudConfigSummary("OneDrive", "", Array.Empty<GameConfig>(), Localization.T("Common.NotConfigured"));
        var cfDir = Path.Combine(config.CloudRoot, Constants.CloudConfigBackupDir);
        if (!Directory.Exists(config.CloudRoot))
            return new CloudConfigSummary("OneDrive", "", [], Localization.T("Err.OneDriveRootMissing", config.CloudRoot));
        if (!Directory.Exists(cfDir))
            return new CloudConfigSummary("OneDrive", "", Array.Empty<GameConfig>(), Localization.T("Common.NoConfigFound"));
        try
        {
            var files = Directory.EnumerateFiles(cfDir, "config_*.json")
                .Select(Path.GetFileName)
                .OfType<string>().Where(IsVersion).OrderDescending(StringComparer.Ordinal);
            return await LatestReadableAsync("OneDrive", files, name =>
                File.ReadAllTextAsync(Path.Combine(cfDir, name), ct), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return new CloudConfigSummary("OneDrive", "", Array.Empty<GameConfig>(), Localization.T("Common.ReadFailed", ex.Message));
        }
    }

    public async Task<CloudConfigSummary> LoadWebDavLatestAsync(AppConfig config, string webDavPassword, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(config.WebDavUrl))
            return new CloudConfigSummary("WebDAV", "", Array.Empty<GameConfig>(), Localization.T("Common.NotConfigured"));
        try
        {
            using var wc = _webDavFactory(config.WebDavUrl, webDavPassword);
            var files = await RemoteVersionsAsync(wc, ct);
            var tmpDir = Path.Combine(Path.GetTempPath(), $"gcs_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmpDir);
            try
            {
                return await LatestReadableAsync("WebDAV", files, async name =>
                {
                    var tmpFile = Path.Combine(tmpDir, "config.json");
                    if (!await wc.GetFileAsync($"{Constants.CloudConfigBackupDir}/{name}", tmpFile, ct))
                        throw new IOException(Localization.T("Common.DownloadFailed"));
                    return await File.ReadAllTextAsync(tmpFile, ct);
                }, ct);
            }
            finally
            {
                FileUtil.DeleteDirectorySafe(tmpDir);
            }
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return new CloudConfigSummary("WebDAV", "", [], Localization.T("Common.NoConfigFound"));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return new CloudConfigSummary("WebDAV", "", Array.Empty<GameConfig>(), Localization.T("Common.ReadFailed", ex.Message));
        }
    }

    private static async Task<CloudConfigSummary> LatestReadableAsync(string source, IEnumerable<string> versions,
        Func<string, Task<string>> read, CancellationToken ct)
    {
        var skipped = 0;
        foreach (var name in versions.Take(Constants.MaxConfigBackups))
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyList<GameConfig> games;
            try
            {
                games = ParseConfigGames(await read(name));
            }
            catch (FileNotFoundException)
            {
                // An older version may still exist if the newest one was just removed on another PC.
                skipped++;
                continue;
            }
            if (games.Count > 0)
                return new CloudConfigSummary(source, name, games, skipped == 0
                    ? Localization.T("Common.Restorable") : Localization.T("CfgRestore.Fallback", skipped));
            skipped++;
        }
        return new CloudConfigSummary(source, "", [], Localization.T(skipped == 0
            ? "Common.NoConfigFound" : "CfgRestore.Unreadable"));
    }

    public static IReadOnlyList<GameConfig> ParseConfigGames(string jsonText)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonText);
            var root = doc.RootElement;
            JsonElement gamesElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                gamesElement = root;
            }
            else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("games", out var g) &&
                     g.ValueKind == JsonValueKind.Array)
            {
                gamesElement = g;
            }
            else
            {
                return Array.Empty<GameConfig>();
            }

            var games = new List<GameConfig>();
            foreach (var item in gamesElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var game = new GameConfig
                {
                    Name = GetString(item, "name"),
                    Save = GetString(item, "save"),
                    Paused = item.TryGetProperty("paused", out var p) && p.ValueKind == JsonValueKind.True,
                    MaxBackups = item.TryGetProperty("max_backups", out var mb) && mb.ValueKind == JsonValueKind.Number &&
                        mb.TryGetInt32(out var max) && max > 0
                        ? max
                        : Constants.DefaultMaxBackups
                };
                if (item.TryGetProperty("backup_methods", out var bm) && bm.ValueKind == JsonValueKind.Array)
                {
                    var methods = new List<string>();
                    foreach (var m in bm.EnumerateArray())
                    {
                        if (m.ValueKind == JsonValueKind.String)
                            methods.Add(m.GetString() ?? "");
                    }
                    if (methods.Count > 0) game.BackupMethods = methods;
                }
                if (!string.IsNullOrWhiteSpace(game.Name) && !string.IsNullOrWhiteSpace(game.Save))
                    games.Add(game);
            }
            return games;
        }
        catch
        {
            return Array.Empty<GameConfig>();
        }
    }

    private static string GetString(JsonElement item, string property)
    {
        return item.TryGetProperty(property, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? ""
            : "";
    }
}
