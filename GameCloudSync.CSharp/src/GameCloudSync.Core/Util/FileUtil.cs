using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Text;
using GameCloudSync.Core.Services;

namespace GameCloudSync.Core.Util;

public static partial class FileUtil
{
    // Stage beside the save directory so the final rename stays on the same volume.
    public static async Task RestoreDirectoryAsync(string destination,
        Func<string, Task> prepare, CancellationToken ct = default, string? expectedSave = null,
        string? expectedContent = null)
    {
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        var parent = Path.GetDirectoryName(target)
            ?? throw new ArgumentException("A volume root cannot be a save directory.", nameof(destination));
        Directory.CreateDirectory(parent);
        var staging = Path.Combine(parent, $".gcs-restore-{Guid.NewGuid():N}");
        var previous = Path.Combine(parent, $".gcs-previous-{Guid.NewGuid():N}");
        ct.ThrowIfCancellationRequested();
        expectedSave ??= SaveFingerprint(target);
        expectedContent ??= ContentFingerprint(target, ct);
        try
        {
            await prepare(staging);
            ct.ThrowIfCancellationRequested();
            if (!EnumerateTree(staging).OfType<FileInfo>().Any())
                throw new InvalidDataException(Localization.T("Err.RestoreEmpty"));
            if (ContentFingerprint(target, ct) != expectedContent)
                throw new IOException(Localization.T("Err.SaveChanged"));
            EnsureUnchanged(target, expectedSave);
            ct.ThrowIfCancellationRequested();
            if (Directory.Exists(target))
                Directory.Move(target, previous);
            try
            {
                // A save written just before the rename belongs back at the original path.
                EnsureUnchanged(previous, expectedSave);
                Directory.Move(staging, target);
            }
            catch
            {
                if (Directory.Exists(previous) && !Directory.Exists(target))
                    Directory.Move(previous, target);
                throw;
            }
        }
        finally
        {
            // Cleanup must not mask a restore failure or report a committed restore as failed.
            try { DeleteDirectorySafe(staging); } catch { }
        }
        try { DeleteDirectorySafe(previous); } catch { }
    }

    // Treat missing and empty as "no saves", but never suppress an enumeration error.
    public static string SaveFingerprint(string folder) => Directory.Exists(folder) ? Fingerprint(folder) : "";

    // Games can reuse a fixed-size slot and preserve its old timestamp. Read the bytes before
    // destructive replacement. Routine status checks only need the much cheaper metadata.
    public static string ContentFingerprint(string folder, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!Directory.Exists(folder)) return "";
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        var empty = true;
        foreach (var file in EnumerateTree(folder).OfType<FileInfo>().OrderBy(f => f.FullName, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            empty = false;
            var relative = Path.GetRelativePath(folder, file.FullName);
            hash.AppendData(Encoding.UTF8.GetBytes($"{relative}|{file.Length}\n"));
            using var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
            int read;
            while ((read = input.Read(buffer)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                hash.AppendData(buffer.AsSpan(0, read));
            }
        }
        return empty ? "" : Convert.ToHexString(hash.GetHashAndReset());
    }

    public static void EnsureUnchanged(string folder, string expected)
    {
        if (SaveFingerprint(folder) != expected)
            throw new IOException(Localization.T("Err.SaveChanged"));
    }

    public static long GetLatestMTime(string folder)
    {
        long latest = 0;
        if (!Directory.Exists(folder))
            return 0;
        try
        {
            foreach (var file in EnumerateTree(folder).OfType<FileInfo>())
            {
                try
                {
                    var mtime = new DateTimeOffset(file.LastWriteTimeUtc).ToUnixTimeSeconds();
                    if (mtime > latest)
                        latest = mtime;
                }
                catch
                {
                    // ignore unreadable files
                }
            }
        }
        catch
        {
            // ignore
        }
        // NOTE: an empty directory must count as "no saves" (0). Falling back
        // to the folder's own LastWriteTime made a freshly auto-created save
        // directory look "modified right now", so a new game with no local
        // save was reported as "local newer" instead of "cloud newer".
        return latest;
    }

    public static long GetFolderSize(string folder)
    {
        long total = 0;
        if (!Directory.Exists(folder))
            return 0;
        try
        {
            foreach (var file in EnumerateTree(folder).OfType<FileInfo>())
            {
                try
                {
                    total += file.Length;
                }
                catch
                {
                    // ignore
                }
            }
        }
        catch
        {
            // ignore
        }
        return total;
    }

    public static string FormatSize(long bytes)
    {
        if (bytes > 1024L * 1024L)
            return $"{bytes / 1024.0 / 1024.0:F2} MB";
        if (bytes > 1024L)
            return $"{bytes / 1024.0:F2} KB";
        return $"{bytes} B";
    }

    public static async Task CopyDirectoryAsync(string sourceDir, string destDir, CancellationToken ct = default)
    {
        if (SavePathPolicy.ContainsDirectory(sourceDir, destDir) || SavePathPolicy.ContainsDirectory(destDir, sourceDir))
            throw new IOException(Localization.T("Hist.PickOutside"));
        Directory.CreateDirectory(destDir);
        var files = new List<FileInfo>();
        foreach (var entry in EnumerateTree(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            if (entry is FileInfo file) files.Add(file);
            else Directory.CreateDirectory(Path.Combine(destDir, Path.GetRelativePath(sourceDir, entry.FullName)));
        }

        await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (file, token) =>
            {
                var relative = Path.GetRelativePath(sourceDir, file.FullName);
                var dest = Path.Combine(destDir, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                await CopyFileAsync(file.FullName, dest, token);
            });
    }

    /// <summary>
    /// Copies a save folder the game may still be writing. Files are opened with full sharing so the
    /// game is never blocked, and the copy is retaken when the folder changed while it was read.
    /// Returns false when the folder never held still; the last copy is kept.
    /// </summary>
    public static async Task<bool> CopyDirectoryConsistentAsync(string sourceDir, string destDir,
        CancellationToken ct = default, int attempts = 3, TimeSpan? retryDelay = null)
    {
        if (SavePathPolicy.ContainsDirectory(sourceDir, destDir) || SavePathPolicy.ContainsDirectory(destDir, sourceDir))
            throw new IOException(Localization.T("Hist.PickOutside"));
        var delay = retryDelay ?? TimeSpan.FromSeconds(1);
        for (var attempt = 1; ; attempt++)
        {
            var before = Fingerprint(sourceDir);
            try
            {
                DeleteDirectorySafe(destDir);
                await CopyDirectoryAsync(sourceDir, destDir, ct);
            }
            catch (IOException) when (attempt < attempts)
            {
                // A file vanished or was exclusively locked mid-save; try again once it settles.
                await Task.Delay(delay, ct);
                continue;
            }
            if (Fingerprint(sourceDir) == before)
                return true;
            if (attempt >= attempts)
                return false;
            await Task.Delay(delay, ct);
        }
    }

    /// <summary>Describes every file's relative path, size and write time; equal fingerprints mean nothing changed.</summary>
    public static string Fingerprint(string folder)
    {
        var entries = EnumerateTree(folder).OfType<FileInfo>()
            .Select(f => $"{Path.GetRelativePath(folder, f.FullName)}|{f.Length}|{f.LastWriteTimeUtc.Ticks}")
            .Order(StringComparer.OrdinalIgnoreCase);
        return string.Join('\n', entries);
    }

    // Never follow a junction back into a parent or copy data through a link. OneDrive placeholders
    // also carry the reparse attribute, but are not links and must still be copied.
    private static IEnumerable<FileSystemInfo> EnumerateTree(string root)
    {
        var stack = new Stack<DirectoryInfo>();
        stack.Push(new DirectoryInfo(root));
        while (stack.TryPop(out var directory))
        {
            if (directory.LinkTarget != null)
                throw new InvalidDataException(Localization.T("SavePath.Link", directory.FullName));
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint) && entry.LinkTarget != null)
                    throw new InvalidDataException(Localization.T("SavePath.Link", entry.FullName));
                if (entry is DirectoryInfo child) stack.Push(child);
                yield return entry;
            }
        }
    }

    public static bool HasAnyFile(string folder)
    {
        try
        {
            return Directory.Exists(folder) && EnumerateTree(folder).OfType<FileInfo>().Any();
        }
        catch
        {
            return false;
        }
    }

    public static async Task CopyFileAsync(string source, string dest, CancellationToken ct = default)
    {
        // Share write/delete access so a game saving at this moment is not refused by our read.
        await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read,
                         FileShare.ReadWrite | FileShare.Delete, 64 * 1024, useAsync: true))
        await using (var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
        {
            await input.CopyToAsync(output, ct);
        }
        // Preserve the source modification time like Python's shutil.copytree (copy2).
        // Must happen after the destination handle is closed, otherwise the OS
        // overwrites the timestamp when the handle is finalized.
        try
        {
            File.SetLastWriteTimeUtc(dest, File.GetLastWriteTimeUtc(source));
        }
        catch
        {
            // best effort
        }
    }

    /// <summary>Deletes a directory safely, handling read-only files (mirrors rmtree_safe).</summary>
    public static void DeleteDirectorySafe(string path)
    {
        if (!Directory.Exists(path))
            return;
        foreach (var file in EnumerateTree(path).OfType<FileInfo>())
        {
            try
            {
                if (file.IsReadOnly) file.IsReadOnly = false;
            }
            catch
            {
                // ignore
            }
        }
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Retry once after a short delay for transient locks.
            Thread.Sleep(200);
            Directory.Delete(path, recursive: true);
        }
    }

    // Profiles every user shares; a path into one of them is the same on every PC.
    private static readonly HashSet<string> SharedProfiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Public", "Default", "Default User", "All Users"
    };

    /// <summary>Expands %APPDATA%-style variables, so a save path can be written the same way on every PC.</summary>
    public static string ExpandSavePath(string saveDir) =>
        string.IsNullOrEmpty(saveDir) ? saveDir : Environment.ExpandEnvironmentVariables(saveDir);

    /// <summary>
    /// Makes a save path that comes from another PC usable here: variables such as %APPDATA% are expanded,
    /// and C:\Users\&lt;olduser&gt;\ becomes the current user's profile folder.
    /// </summary>
    public static string FixSavePath(string saveDir)
    {
        var path = ExpandSavePath(saveDir);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(profile))
            return path;
        return UserPathRegex().Replace(path,
            match => SharedProfiles.Contains(match.Groups[1].Value) ? match.Value : profile + @"\", 1);
    }

    /// <summary>Applies the mtime encoded in a WebDAV backup folder name to all files under targetDir.</summary>
    public static void ApplyBackupMTime(string backupName, string targetDir)
    {
        var (_, mtime) = BackupName.Parse(backupName);
        if (mtime <= 0 || !Directory.Exists(targetDir))
            return;
        var stamp = DateTimeOffset.FromUnixTimeSeconds(mtime).UtcDateTime;
        foreach (var file in EnumerateTree(targetDir).OfType<FileInfo>())
        {
            try
            {
                file.LastWriteTimeUtc = stamp;
            }
            catch
            {
                // best effort
            }
        }
    }

    public static void TryOpenInExplorer(string path)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
        }
        catch
        {
            // ignore
        }
    }

    public static void TryOpenBrowser(string url)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch
        {
            // ignore
        }
    }

    [GeneratedRegex(@"^C:\\Users\\([^\\]+)\\", RegexOptions.IgnoreCase)]
    private static partial Regex UserPathRegex();
}
