using GameCloudSync.Core.Models;
using GameCloudSync.Core.Util;

namespace GameCloudSync.Core.Services;

public sealed partial class BackupService
{
    private static void ValidateHistoryEntry(GameConfig game, string name, AppConfig config, bool webDav)
    {
        var error = GameNames.Validate(game.Name, Array.Empty<GameConfig>());
        if (error != GameNameError.None)
            throw new InvalidDataException(GameNames.Describe(error, game.Name));
        if (!BackupName.IsFolderName(name))
            throw new InvalidDataException(Localization.T("Hist.InvalidName", name));
        if (webDav ? string.IsNullOrWhiteSpace(config.WebDavUrl) : !Path.IsPathFullyQualified(config.CloudRoot))
            throw new InvalidOperationException(Localization.T("Status.NoTarget"));
    }

    /// <summary>Export a version without replacing anything, including an earlier download of the same name.</summary>
    public async Task<string> ExportBackupAsync(GameConfig game, string name, AppConfig config, string password,
        bool webDav, string destination, CancellationToken ct = default)
    {
        ValidateHistoryEntry(game, name, config, webDav);
        ct.ThrowIfCancellationRequested();
        if (!Directory.Exists(destination))
            throw new DirectoryNotFoundException(destination);
        if ((!string.IsNullOrEmpty(config.CloudRoot) &&
             SavePathPolicy.ContainsDirectory(Path.Combine(config.CloudRoot, game.Name), destination)) ||
            SavePathPolicy.ContainsDirectory(game.Save, destination) ||
            config.Games.Any(g => SavePathPolicy.ContainsDirectory(g.Save, destination) ||
                (!string.IsNullOrEmpty(config.CloudRoot) &&
                 SavePathPolicy.ContainsDirectory(Path.Combine(config.CloudRoot, g.Name), destination))))
            throw new IOException(Localization.T("Hist.PickOutside"));

        var staging = Path.Combine(destination, $".gcs-download-{Guid.NewGuid():N}");
        try
        {
            if (webDav)
            {
                using var client = _webDavFactory(config.WebDavUrl, password);
                await EnsurePublishedAsync(client, game.Name, name, ct);
                await client.DownloadDirAsync($"{game.Name}/{name}", staging, ct);
                FileUtil.ApplyBackupMTime(name, staging);
            }
            else
            {
                await CopyRestoreSourceAsync(Path.Combine(config.CloudRoot, game.Name, name), staging, ct);
            }
            if (!Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories).Any())
                throw new InvalidDataException(Localization.T("Hist.EmptyDownload"));
            var final = Path.Combine(destination, name);
            for (var n = 2; Path.Exists(final); n++)
                final = Path.Combine(destination, $"{name} ({n})");
            ct.ThrowIfCancellationRequested();
            // Directory.Move fails without replacing the destination if another download just got there.
            Directory.Move(staging, final);
            return final;
        }
        finally
        {
            try { FileUtil.DeleteDirectorySafe(staging); } catch { /* only our staging directory */ }
        }
    }

    public async Task DeleteBackupAsync(GameConfig game, string name, AppConfig config, string password,
        bool webDav, CancellationToken ct = default)
    {
        ValidateHistoryEntry(game, name, config, webDav);
        ct.ThrowIfCancellationRequested();
        if (webDav)
        {
            using var client = _webDavFactory(config.WebDavUrl, password);
            await DeleteRemoteVersionAsync(client, game.Name, name, ct);
            return;
        }
        var path = Path.Combine(config.CloudRoot, game.Name, name);
        if (!Directory.Exists(path))
            throw new DirectoryNotFoundException(path);
        if (config.Games.Append(game).Any(g => SavePathPolicy.ContainsDirectory(path, g.Save) ||
                SavePathPolicy.ContainsDirectory(g.Save, path)))
            throw new IOException(Localization.T("Hist.ContainsSave"));
        FileUtil.DeleteDirectorySafe(path);
    }

    private static async Task DeleteRemoteVersionAsync(WebDavClient client, string game, string name, CancellationToken ct)
    {
        if (!await client.DeleteCollectionAsync($"{game}/{name}", ct))
            throw new IOException(Localization.T("Hist.DeleteFailed", name));
        if (BackupName.NeedsCompletion(name))
            await client.DeletePathAsync($"{game}/{BackupName.CompletionFile(name)}", ct);
    }
}
