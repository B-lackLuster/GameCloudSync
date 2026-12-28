using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GameCloudSync.Core.Models;

namespace GameCloudSync.Core.Services;

/// <summary>
/// Unfinished automatic uploads. A retry is valid only for the original save and destination settings.
/// The file never contains credentials, URLs, local paths or save data.
/// </summary>
internal sealed class PendingBackupStore(string dataDir)
{
    internal sealed record Published(string Name, long MTime, string Fingerprint);
    internal sealed record Entry(string Location, Dictionary<string, Published> Completed, bool HistoryChanged = false);

    private readonly string _path = Path.Combine(dataDir, Constants.RetryStateFileName);
    private readonly object _lock = new();
    private Dictionary<string, Entry>? _items;

    internal static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static string Location(GameConfig game, AppConfig config) =>
        Digest(JsonSerializer.Serialize(new[] { game.Name, game.Save, config.CloudRoot, config.WebDavUrl,
            config.WebDavUsername, string.Join(',', BackupService.TargetsFor(game, config)) }));

    public Entry? Get(GameConfig game, AppConfig config)
    {
        lock (_lock)
            return Items().TryGetValue(game.Name, out var item) && item.Location == Location(game, config)
                ? item : null;
    }

    public void Record(GameConfig game, AppConfig config, BackupResult result, Action<string> log)
    {
        lock (_lock)
        {
            if (!result.HasFailures)
            {
                Clear(game.Name, log);
                return;
            }
            var old = Get(game, config);
            if (old?.HistoryChanged == true) return;
            if (result.NeedsDecision && old == null) return;
            var completed = old == null ? new Dictionary<string, Published>() : new(old.Completed);
            foreach (var (target, version) in result.PublishedVersions)
                completed[target] = version;
            Items()[game.Name] = new Entry(Location(game, config), completed);
            Save(log);
        }
    }

    public void MarkHistoryChanged(GameConfig game, AppConfig config, Action<string> log)
    {
        lock (_lock)
        {
            Items()[game.Name] = new Entry(Location(game, config), [], HistoryChanged: true);
            Save(log);
        }
    }

    public void Clear(string gameName, Action<string>? log = null)
    {
        lock (_lock)
            if (Items().Remove(gameName)) Save(log);
    }

    private Dictionary<string, Entry> Items()
    {
        if (_items != null) return _items;
        _items = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(_path))
            {
                var stored = JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(_path));
                foreach (var (name, value) in stored ?? [])
                    if (value?.Completed != null && value.Completed.Values.All(v => v != null))
                        _items[name] = value;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // No usable record means no automatic replay. A new save can still be backed up.
        }
        return _items;
    }

    private void Save(Action<string>? log)
    {
        try
        {
            if (Items().Count == 0)
                File.Delete(_path);
            else
            {
                File.WriteAllText(_path + ".tmp", JsonSerializer.Serialize(Items()));
                File.Move(_path + ".tmp", _path, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Invoke(Localization.T("Log.RetryNotSaved", ex.Message));
        }
    }
}
