using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using GameCloudSync.Core;
using GameCloudSync.Core.Models;
using GameCloudSync.Core.Services;
using GameCloudSync.Core.Util;

namespace GameCloudSync.App.ViewModels;

public sealed partial class MainViewModel
{
    /// <summary>Ask only about valid entries. No live settings, credentials or sync state change before commit.</summary>
    internal (int Imported, int FixedPaths) ImportConfig(string text, Func<string, string?> chooseRoot,
        Func<string, bool> replaceGame, Func<string, bool> importWebDav)
    {
        var root = JsonNode.Parse(text);
        var settings = root as JsonObject;
        var list = root as JsonArray ?? settings?["games"] as JsonArray
            ?? throw new InvalidDataException(Localization.T("Msg.ImportBadFormat"));
        if (list.Count == 0) throw new InvalidDataException(Localization.T("Msg.ImportNoGames"));
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        var imported = list.Deserialize<List<GameConfig?>>(options)!;
        var draft = _config.CopyForEdit();
        var accepted = new List<GameConfig>();
        var replacements = new List<GameConfig>();
        var fixedPaths = 0;
        var chosen = chooseRoot(draft.CloudRoot);
        if (chosen != null && chosen != draft.CloudRoot)
        {
            if (!Path.IsPathFullyQualified(chosen) || !Directory.Exists(chosen))
                throw new IOException(Localization.T("Err.OneDriveRootMissing", chosen));
            draft.CloudRoot = chosen;
            var conflicts = draft.Games.Where(g => SavePathPolicy.OverlapProblem(g, draft) != null)
                .Select(g => g.Name).ToList();
            if (conflicts.Count > 0)
                throw new InvalidDataException(Localization.T("Set.CloudRootConflict", string.Join("\n", conflicts)));
        }

        foreach (var game in imported)
        {
            if (game == null) continue;
            var nameError = GameNames.Validate(game.Name, accepted);
            if (nameError != GameNameError.None)
            {
                AppendLog(Localization.T("Log.GameSkippedInvalid", game.Name, GameNames.Describe(nameError, game.Name)));
                continue;
            }
            var original = game.Save ?? "";
            game.Save = FileUtil.FixSavePath(original);
            var pathError = SavePathPolicy.Validate(game.Save, game.Name, draft.CloudRoot);
            var reason = pathError == SavePathError.None
                ? SavePathPolicy.OverlapProblem(game, draft) : SavePathPolicy.Describe(pathError);
            if (reason != null)
            {
                AppendLog(Localization.T("Log.GameSkippedInvalid", game.Name, reason));
                continue;
            }
            game.BackupMethods ??= [];
            if (game.BackupMethods.Count == 0) game.BackupMethods.Add(Constants.MethodOneDrive);
            if (game.MaxBackups <= 0) game.MaxBackups = Constants.DefaultMaxBackups;
            var existing = draft.Games.FirstOrDefault(g => string.Equals(g.Name, game.Name, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                if (!replaceGame(game.Name))
                {
                    AppendLog(Localization.T("Log.GameSkippedInvalid", game.Name,
                        GameNames.Describe(GameNameError.Duplicate, game.Name)));
                    continue;
                }
                replacements.Add(existing);
                draft.Games.Remove(existing);
            }
            if (original != game.Save) fixedPaths++;
            accepted.Add(game);
            draft.Games.Add(game);
        }
        if (accepted.Count == 0) return (0, 0);

        if (settings?["default_max_backups"]?.GetValue<int>() is int max and > 0 and <= 99)
            draft.DefaultMaxBackups = max;
        if (settings?["default_download_source"]?.GetValue<string>() is { } source &&
            source is Constants.MethodOneDrive or Constants.MethodWebDav or Constants.SourceAsk)
            draft.DefaultDownloadSource = source;
        string? password = null;
        if (string.IsNullOrEmpty(draft.WebDavUrl) && settings?["webdav_url"]?.GetValue<string>() is { Length: > 0 } url)
        {
            var error = WebDavUrl.Normalize(url, out var normalized);
            if (error != WebDavUrlError.None || normalized.Length == 0 || new Uri(normalized).UserInfo.Length > 0)
                throw new InvalidDataException(Localization.T("Msg.ImportBadFormat"));
            if (importWebDav(normalized))
            {
                draft.WebDavUrl = normalized;
                draft.WebDavUsername = settings["webdav_username"]?.GetValue<string>() ?? "";
                password = settings["webdav_password"]?.GetValue<string>() ?? "";
            }
        }
        SaveSettings(draft, password);
        foreach (var old in replacements)
        {
            var current = Games.FirstOrDefault(item => item.Game == old);
            if (current != null) Games.Remove(current);
            var replacement = accepted.First(g => string.Equals(g.Name, old.Name, StringComparison.OrdinalIgnoreCase));
            OnGameEdited(old.Name, old.Save, replacement);
        }
        foreach (var game in accepted) Games.Add(new GameItemViewModel(game));
        RestartMonitoringIfActive();
        return (accepted.Count, fixedPaths);
    }

    private int CommitCloudGames(IReadOnlyList<GameConfig> games)
    {
        var accepted = NewCloudGames(games, logInvalid: true);
        if (accepted.Count == 0) return 0;
        var draft = _config.CopyForEdit();
        foreach (var game in accepted)
        {
            var copy = new GameConfig
            {
                Name = game.Name, Save = FileUtil.FixSavePath(game.Save), Paused = game.Paused,
                BackupMethods = [.. game.BackupMethods], MaxBackups = game.MaxBackups
            };
            draft.Games.Add(copy);
        }
        SaveSettings(draft);
        foreach (var game in draft.Games.TakeLast(accepted.Count)) Games.Add(new GameItemViewModel(game));
        _monitoring.RestartIfActive();
        return accepted.Count;
    }
}
