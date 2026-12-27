using GameCloudSync.Core.Models;
using GameCloudSync.Core.Util;

namespace GameCloudSync.Core.Services;

/// <summary>The save and source shown in the overwrite prompt.</summary>
public sealed record RestoreReview(string Location, string Method, string Source, string LocalFingerprint,
    string LocalContent, string? SourceFingerprint, string? SourceContent, long LocalTime, long SourceTime)
{
    public const string Snapshot = "snapshot";

    internal RestoreReview Verify(GameConfig game, AppConfig? config, string method, string source)
    {
        if (config == null || Location != PendingBackupStore.Location(game, config) || Method != method ||
            !string.Equals(Source, source, method == Constants.MethodWebDav
                ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
            throw new IOException(Localization.T("Sync.Recheck"));
        return this;
    }
}

public sealed partial class BackupService
{
    public RestoreReview ReviewRestore(GameConfig game, AppConfig config, BackupSource source, CancellationToken ct = default)
    {
        var problem = SavePathPolicy.Validate(game.Save, game.Name, config.CloudRoot);
        if (problem != SavePathError.None)
            throw new InvalidOperationException(SavePathPolicy.Describe(problem));
        ValidateRestoreLocation(game, config);
        var webDav = source.Method == Constants.MethodWebDav;
        if (source.Method == RestoreReview.Snapshot)
            ValidateSnapshotPath(game, source.Path);
        else
        {
            ValidateHistoryEntry(game, webDav ? source.Path : Path.GetFileName(source.Path), config, webDav);
            if (!webDav && !string.Equals(Path.GetDirectoryName(source.Path),
                    Path.Combine(config.CloudRoot, game.Name), StringComparison.OrdinalIgnoreCase))
                throw new IOException(Localization.T("Sync.Recheck"));
        }
        var location = PendingBackupStore.Location(game, config);
        var local = FileUtil.SaveFingerprint(game.Save);
        var localContent = FileUtil.ContentFingerprint(game.Save, ct);
        var remote = webDav ? null : FileUtil.Fingerprint(source.Path);
        var remoteContent = webDav ? null : FileUtil.ContentFingerprint(source.Path, ct);
        FileUtil.EnsureUnchanged(game.Save, local);
        return new RestoreReview(location, source.Method, source.Path, local, localContent, remote, remoteContent,
            FileUtil.GetLatestMTime(game.Save), source.Method == RestoreReview.Snapshot ? 0 : GetBackupMTime(source));
    }
}
