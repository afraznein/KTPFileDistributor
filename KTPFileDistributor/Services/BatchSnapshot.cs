using System.Security.Cryptography;
using KTPFileDistributor.Models;
using Microsoft.Extensions.Logging;

namespace KTPFileDistributor.Services;

/// <summary>
/// One batch's view of the watch tree, frozen at batch start: each file is copied once to a
/// private directory and hashed, and every target is sent that copy. The operation for each
/// path comes from whether the local file exists now, not from the event that queued it.
/// </summary>
public sealed class BatchSnapshot : IDisposable
{
    public List<FileChangeEvent> Files { get; } = new();
    public List<FileChangeEvent> Deferred { get; } = new();
    public List<(FileChangeEvent File, string Error)> Failures { get; } = new();
    public string Directory { get; }

    private BatchSnapshot(string directory) => Directory = directory;

    /// <param name="afterCopy">Test seam: runs between the copy and the second stat.</param>
    public static BatchSnapshot Create(
        IReadOnlyList<FileChangeEvent> changes,
        string snapshotRoot,
        ILogger logger,
        Action<FileChangeEvent>? afterCopy = null)
    {
        var dir = Path.Combine(snapshotRoot, $"batch-{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}");
        var snapshot = new BatchSnapshot(dir);
        var index = 0;

        foreach (var change in changes)
        {
            if (System.IO.Directory.Exists(change.FullPath))
                continue;

            if (!File.Exists(change.FullPath))
            {
                // Only a real delete (or the old name of a rename) deletes remotely. A file that
                // vanished under a pending change, e.g. its directory was moved away, stays on
                // the fleet and is reported, rather than deleted on a timing accident.
                if (change.ChangeType == WatcherChangeTypes.Deleted)
                    snapshot.Files.Add(With(change, FileOperation.Delete, null, 0, null));
                else
                {
                    logger.LogWarning("{File} is gone but no delete was seen; left on every host", change.RelativePath);
                    snapshot.Failures.Add((change, "gone without a delete event; not deleted remotely"));
                }
                continue;
            }

            try
            {
                System.IO.Directory.CreateDirectory(dir);
                var copy = Path.Combine(dir, (index++).ToString());

                var before = new FileInfo(change.FullPath);
                var beforeLength = before.Length;
                var beforeWrite = before.LastWriteTimeUtc;

                File.Copy(change.FullPath, copy, overwrite: true);
                afterCopy?.Invoke(change);

                var after = new FileInfo(change.FullPath);
                var copied = new FileInfo(copy);
                if (!after.Exists || after.Length != beforeLength || after.LastWriteTimeUtc != beforeWrite
                    || copied.Length != beforeLength)
                {
                    // Still being written. The writer's later events re-queue it.
                    File.Delete(copy);
                    logger.LogWarning("{File} changed while being snapshotted; deferred to a later batch",
                        change.RelativePath);
                    snapshot.Deferred.Add(change);
                    continue;
                }

                snapshot.Files.Add(With(change, FileOperation.Upload, copy, beforeLength, Md5Hex(copy), beforeWrite));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogError(ex, "Could not snapshot {File}; it was not sent", change.RelativePath);
                snapshot.Failures.Add((change, ex.Message));
            }
        }

        return snapshot;
    }

    public static string Md5Hex(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(MD5.HashData(stream)).ToLowerInvariant();
    }

    private static FileChangeEvent With(FileChangeEvent e, FileOperation op, string? snapshotPath, long size, string? md5,
        DateTime? lastWriteUtc = null) => new()
    {
        FullPath = e.FullPath,
        RelativePath = e.RelativePath,
        ChangeType = e.ChangeType,
        DetectedAt = e.DetectedAt,
        FileSize = size,
        Operation = op,
        SnapshotPath = snapshotPath,
        Md5 = md5,
        LastWriteUtc = lastWriteUtc
    };

    public void Dispose()
    {
        try
        {
            if (System.IO.Directory.Exists(Directory))
                System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Leaves a temp directory behind; never worth failing a batch over.
        }
    }

    /// <summary>
    /// True when <paramref name="candidate"/> is <paramref name="root"/> or below it.
    /// </summary>
    public static bool IsUnder(string candidate, string root)
    {
        var c = Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return c.Equals(r, comparison) || c.StartsWith(r + Path.DirectorySeparatorChar, comparison);
    }
}
