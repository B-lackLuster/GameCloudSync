using GameCloudSync.Core.Models;
using GameCloudSync.Core.Util;

namespace GameCloudSync.Core.Services;

/// <summary>One observation of both endpoints. An unavailable endpoint is never treated as an empty one.</summary>
public sealed record SyncPlan(SyncStatus Status, BackupSource? Source, long LocalTime, long CloudTime,
    string LocalFingerprint, long Baseline, string? OneDriveVersion, string? WebDavVersion,
    string SavePath, string CloudRoot, string Server, string Username, string Methods)
{
    public bool CloudVersionsDiffer { get; init; }
    public bool NeedsManualSync { get; init; }
    public string GameName { get; init; } = "";
    public RestoreReview? Review { get; init; }
    public IReadOnlyDictionary<string, string[]> Histories { get; init; } = new Dictionary<string, string[]>();
    public bool CanRestoreInBatch => Source is not null &&
        Status.Kind is SyncStatusKind.CloudNew or SyncStatusKind.Synced;

    public bool SameVersionsAs(SyncPlan earlier) =>
        GameName == earlier.GameName && NeedsManualSync == earlier.NeedsManualSync &&
        LocalFingerprint == earlier.LocalFingerprint && Baseline == earlier.Baseline &&
        LocalTime == earlier.LocalTime && CloudTime == earlier.CloudTime &&
        OneDriveVersion == earlier.OneDriveVersion && WebDavVersion == earlier.WebDavVersion &&
        Source == earlier.Source && Status.Kind == earlier.Status.Kind &&
        SavePath == earlier.SavePath && CloudRoot == earlier.CloudRoot && Server == earlier.Server &&
        Username == earlier.Username && Methods == earlier.Methods;
}

public sealed partial class BackupService
{
    /// <summary>Read all configured destinations before choosing a direction, regardless of download preference.</summary>
    public async Task<SyncPlan> PlanSyncAsync(GameConfig game, AppConfig config, string password,
        string? preference = null, CancellationToken ct = default, bool reviewRestore = false)
    {
        ct.ThrowIfCancellationRequested();
        var nameError = GameNames.Validate(game.Name, Array.Empty<GameConfig>());
        if (nameError != GameNameError.None)
            throw new InvalidDataException(GameNames.Describe(nameError, game.Name));
        var targets = TargetsFor(game, config);
        var location = (game.Name, game.Save, config.CloudRoot, config.WebDavUrl, config.WebDavUsername, Methods: string.Join(',', targets));
        var oneDrive = targets.Contains(Constants.TargetOneDrive);
        var pathError = SavePathPolicy.Validate(game.Save, game.Name, oneDrive ? config.CloudRoot : "");
        if (pathError != SavePathError.None)
            throw new InvalidOperationException(SavePathPolicy.Describe(pathError));
        if (SavePathPolicy.OverlapProblem(game, config) is { } overlap)
            throw new InvalidOperationException(overlap);
        var fingerprint = FileUtil.SaveFingerprint(game.Save);
        var local = FileUtil.GetLatestMTime(game.Save);
        var baseline = _baselines?.Get(game.Name) ?? 0;
        if (_baselines?.NeedsManualSync(game.Name) == true || HistoryChanged(game, config))
            return new SyncPlan(HistoryChanged(game, config) ? HistoryChangedStatus() : RollbackStatus(),
                null, local, 0, fingerprint, baseline, null, null,
                location.Save, location.CloudRoot, location.WebDavUrl, location.WebDavUsername,
                location.Methods) { NeedsManualSync = true, GameName = location.Name };
        BackupSource? od = null, wd = null;
        var histories = new Dictionary<string, string[]>();
        long odTime = 0, wdTime = 0;
        DateTime? last = null;
        if (oneDrive)
        {
            if (!Directory.Exists(config.CloudRoot))
                throw new IOException(Localization.T("Err.OneDriveRootMissing", config.CloudRoot));
            var names = await ListOneDriveBackupsAsync(game, config, ct);
            histories[Constants.TargetOneDrive] = names.ToArray();
            if (names.Count > 0)
            {
                od = new BackupSource(Constants.TargetOneDrive, Constants.MethodOneDrive,
                    Path.Combine(config.CloudRoot, game.Name, names[0]));
                odTime = GetBackupMTime(od);
                last = BackupTimeOf(names[0]);
            }
        }
        if (targets.Contains(Constants.TargetWebDav))
        {
            var entries = await ListWebDavBackupsOrThrowAsync(game, config, password, ct);
            histories[Constants.TargetWebDav] = entries.Select(e => e.Name).ToArray();
            if (entries.Count > 0)
            {
                wd = new BackupSource(Constants.TargetWebDav, Constants.MethodWebDav, entries[0].Name);
                wdTime = BackupName.Parse(wd.Path).MTime;
                last = Newer(last, BackupTimeOf(wd.Path));
            }
        }
        ct.ThrowIfCancellationRequested();
        if (location != (game.Name, game.Save, config.CloudRoot, config.WebDavUrl, config.WebDavUsername,
                string.Join(',', TargetsFor(game, config))))
            throw new IOException(Localization.T("Sync.Recheck"));
        FileUtil.EnsureUnchanged(game.Save, fingerprint);
        var source = (preference ?? config.DefaultDownloadSource) switch
        {
            Constants.MethodOneDrive when od != null => od,
            Constants.MethodWebDav when wd != null => wd,
            _ => odTime > wdTime ? od : wd ?? od
        };
        var status = targets.Count == 0
            ? new SyncStatus(Localization.T("Status.NoTarget"), SyncStatusKind.NotConfigured)
            : CompareVersions(game, local, odTime, wdTime, od != null, wd != null, last);
        var review = reviewRestore && source != null &&
            status.Kind is SyncStatusKind.CloudNew or SyncStatusKind.Conflict or SyncStatusKind.Synced
            ? ReviewRestore(game, config, source, ct) : null;
        if (review != null && (review.LocalFingerprint != fingerprint ||
            (source == od && review.SourceTime != odTime)))
            throw new IOException(Localization.T("Sync.Recheck"));
        return new SyncPlan(status, source, local, source == od ? odTime : wdTime, fingerprint, baseline,
            od?.Path, wd?.Path, location.Save, location.CloudRoot, location.WebDavUrl, location.WebDavUsername,
            location.Methods) { Review = review, Histories = histories, GameName = location.Name,
                CloudVersionsDiffer = od != null && wd != null &&
                Math.Abs(odTime - wdTime) > Constants.SyncThresholdSeconds };
    }

    public async Task VerifyPlanAsync(GameConfig game, AppConfig config, string password, SyncPlan earlier,
        CancellationToken ct = default)
    {
        var current = await PlanSyncAsync(game, config, password, earlier.Source?.Method, ct);
        if (!current.SameVersionsAs(earlier))
            throw new IOException(Localization.T("Sync.Recheck"));
    }

    /// <summary>Check each destination before a watcher or a newly added game may advance its history.</summary>
    public async Task<BackupResult> RunGuardedBackupAsync(GameConfig game, AppConfig config, string password,
        Action<string> log, IReadOnlyCollection<string>? onlyTargets = null, CancellationToken ct = default)
    {
        var result = await CheckAndUploadAsync(game, config, password, log, onlyTargets, ct);
        _baselines?.Pending.Record(game, config, result, log);
        return result;
    }

    private async Task<BackupResult> CheckAndUploadAsync(GameConfig game, AppConfig config, string password,
        Action<string> log, IReadOnlyCollection<string>? onlyTargets, CancellationToken ct)
    {
        var allowed = new List<string>();
        var blocked = new BackupResult();
        if (_baselines?.NeedsManualSync(game.Name) == true || HistoryChanged(game, config))
        {
            blocked.NeedsDecision = true;
            blocked.Failures.Add(new BackupFailure("", Localization.T(HistoryChanged(game, config)
                ? "Err.HistoryChanged" : "Status.RollbackDetail")));
            return blocked;
        }
        var knownTimes = new List<long>();
        var histories = new Dictionary<string, string[]>();
        var previous = _baselines?.Pending.Get(game, config);
        foreach (var target in TargetsFor(game, config))
        {
            if (previous == null && onlyTargets != null && !onlyTargets.Contains(target)) continue;
            ct.ThrowIfCancellationRequested();
            string? issue = null;
            try
            {
                var endpoint = new GameConfig
                {
                    Name = game.Name, Save = game.Save,
                    BackupMethods = [target == Constants.TargetOneDrive ? Constants.MethodOneDrive : Constants.MethodWebDav]
                };
                var plan = await PlanSyncAsync(endpoint, config, password, ct: ct);
                if (plan.NeedsManualSync)
                {
                    blocked.NeedsDecision = true;
                    blocked.Failures.Add(new BackupFailure(target, plan.Status.Detail ?? plan.Status.Text));
                    return blocked;
                }
                histories[target] = plan.Histories[target];
                if (previous != null && previous.Completed.TryGetValue(target, out var ours))
                {
                    // Only our exact previously published version may be treated as a partial success.
                    var version = plan.Source == null ? null : Path.GetFileName(plan.Source.Path);
                    if (version == ours.Name && plan.CloudTime == ours.MTime)
                    {
                        if (PendingBackupStore.Digest(plan.LocalFingerprint) != ours.Fingerprint)
                        {
                            if (plan.LocalTime < ours.MTime - Constants.SyncThresholdSeconds)
                            {
                                blocked.NeedsDecision = true;
                                blocked.Failures.Add(new BackupFailure(target, Localization.T("Sync.Blocked")));
                            }
                            else
                                allowed.Add(target);
                        }
                        continue;
                    }
                    if (plan.Source != null)
                    {
                        blocked.NeedsDecision = true;
                        blocked.Failures.Add(new BackupFailure(target, Localization.T("Sync.Recheck")));
                        continue;
                    }
                }
                if (plan.CloudTime > 0) knownTimes.Add(plan.CloudTime);
                if (plan.Status.Kind is SyncStatusKind.CloudNew or SyncStatusKind.Conflict or SyncStatusKind.Error)
                {
                    issue = plan.Status.Text + " · " + Localization.T("Sync.Blocked");
                    blocked.NeedsDecision = true;
                }
                else
                    allowed.Add(target);
            }
            catch (Exception ex) when (!IsCancelled(ex, ct))
            {
                issue = WebDavClient.DescribeException(ex);
            }
            if (issue != null)
            {
                blocked.Failures.Add(new BackupFailure(target, issue));
                log(Localization.T("Log.BackupFailed", game.Name, target, issue));
            }
        }
        // A known conflict concerns this game's baseline across both targets. Don't advance either one.
        if (blocked.NeedsDecision || allowed.Count == 0)
            return blocked;
        if (knownTimes.Count > 1 && knownTimes.Max() - knownTimes.Min() > Constants.SyncThresholdSeconds)
        {
            blocked.NeedsDecision = true;
            var issue = Localization.T("Status.DivergedDetail");
            blocked.Failures.Add(new BackupFailure(string.Join(", ", allowed), issue));
            log(Localization.T("Log.BackupFailed", game.Name, string.Join(", ", allowed), issue));
            return blocked;
        }
        var result = await RunBackupAsync(game, config, password, log, allowed, ct,
            rememberSync: !blocked.HasFailures, histories: histories);
        result.Failures.AddRange(blocked.Failures);
        return result;
    }

    private static SyncStatus RollbackStatus() => new(Localization.T("Status.Rollback"), SyncStatusKind.Conflict,
        Detail: Localization.T("Status.RollbackDetail"));

    private static SyncStatus HistoryChangedStatus() => new(Localization.T("Status.HistoryChanged"),
        SyncStatusKind.Conflict, Detail: Localization.T("Err.HistoryChanged"));

    private SyncStatus CompareVersions(GameConfig game, long local, long odTime, long wdTime,
        bool hasOdVersion, bool hasWdVersion, DateTime? last)
    {
        SyncStatus Status(string key, SyncStatusKind kind, string? detail = null) =>
            new(Localization.T(key), kind, last, detail);
        if ((hasOdVersion && odTime <= 0) || (hasWdVersion && wdTime <= 0))
            return Status("Status.Unverified", SyncStatusKind.Error, Localization.T("Status.UnverifiedDetail"));
        if (hasOdVersion && hasWdVersion && Math.Abs(odTime - wdTime) > Constants.SyncThresholdSeconds)
            return Status("Status.Diverged", SyncStatusKind.Conflict, Localization.T("Status.DivergedDetail"));
        var cloud = Math.Max(odTime, wdTime);
        if (cloud == 0)
            return local == 0 ? Status("Status.NoSaves", SyncStatusKind.NoSaves)
                : Status("Status.WaitingFirst", SyncStatusKind.LocalNew);
        if (local == 0)
            return Status("Status.LocalEmpty", SyncStatusKind.CloudNew);
        if (ChangedOnBothSides(game, local, cloud))
            return Status("Status.Conflict", SyncStatusKind.Conflict,
                Localization.T("Status.ConflictDetail", RelativeTime.FormatUnix(_baselines!.Get(game.Name))));
        if (local - cloud > Constants.SyncThresholdSeconds)
            return Status("Status.LocalNew", SyncStatusKind.LocalNew);
        if (cloud - local > Constants.SyncThresholdSeconds)
            return Status("Status.CloudNew", SyncStatusKind.CloudNew);
        return Status("Status.Synced", SyncStatusKind.Synced);
    }
}
