using System.Globalization;
using System.Text.RegularExpressions;

namespace GameCloudSync.Core.Util;

public static partial class BackupName
{
    // Also accept older save_* folders, but never interpret a server-provided name as a path.
    public static bool IsFolderName(string name) =>
        name.StartsWith("save_", StringComparison.Ordinal) && name.Length > 5 &&
        name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !name.EndsWith('.') && !name.EndsWith(' ');

    // The history may show legacy names; automatic pruning must only touch names the app generates.
    [GeneratedRegex(@"^save_\d{8}_\d{6}(?:_(?:\d+|p\d{7}_[0-9a-f]{32}))?(?:_mtime\d+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex ManagedPattern();

    public static bool IsManaged(string name) =>
        ManagedPattern().IsMatch(name) && ToDateTime(Parse(name).Timestamp) != null;

    public static bool NeedsCompletion(string name) => name.Length > 22 && name.AsSpan(20).StartsWith("_p");

    public static string CompletionFile(string name) => "complete_" + name;

    public static long Sequence(string name)
    {
        var stamp = Parse(name).Timestamp;
        if (stamp.Length <= 16) return 0;
        var suffix = stamp[16..];
        if (suffix.StartsWith('p')) suffix = suffix[1..].Split('_')[0];
        return long.TryParse(suffix, out var n) ? n : 0;
    }

    /// <summary>Parses a backup folder name into (timestamp text, encoded mtime or 0).</summary>
    public static (string Timestamp, long MTime) Parse(string name)
    {
        try
        {
            var ts = name.StartsWith("save_", StringComparison.Ordinal) ? name[5..] : name;
            var idx = ts.IndexOf("_mtime", StringComparison.Ordinal);
            if (idx >= 0)
            {
                var mtimePart = ts[(idx + "_mtime".Length)..];
                return (ts[..idx], long.TryParse(mtimePart, out var mt) ? mt : 0);
            }
            return (ts, 0);
        }
        catch
        {
            return ("00000000_000000", 0);
        }
    }

    public static DateTime? ToDateTime(string timestamp)
    {
        // Two backups within the same second are told apart by a "_2"-style suffix.
        if (timestamp.Length > 15 && timestamp[15] == '_')
            timestamp = timestamp[..15];
        return DateTime.TryParseExact(
            timestamp,
            "yyyyMMdd_HHmmss",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var dt) ? dt : null;
    }

    public static string FormatConfigTime(string filename)
    {
        if (string.IsNullOrEmpty(filename))
            return "-";
        var ts = filename.StartsWith("config_", StringComparison.Ordinal) ? filename[7..] : filename;
        if (ts.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            ts = ts[..^5];
        return ToDateTime(ts)?.ToString("yyyy-MM-dd HH:mm:ss") ?? filename;
    }
}
