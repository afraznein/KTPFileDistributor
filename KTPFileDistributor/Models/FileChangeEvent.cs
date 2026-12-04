namespace KTPFileDistributor.Models;

/// <summary>
/// What a batch actually does with a path, decided from the local file at batch start
/// rather than from the watcher event that queued it.
/// </summary>
public enum FileOperation
{
    Upload,
    Delete
}

/// <summary>
/// Represents a file change that needs to be distributed
/// </summary>
public class FileChangeEvent
{
    /// <summary>
    /// Full local path to the file
    /// </summary>
    public string FullPath { get; set; } = string.Empty;

    /// <summary>
    /// Relative path from the watch directory (used for remote path)
    /// </summary>
    public string RelativePath { get; set; } = string.Empty;

    /// <summary>
    /// Type of change (Created, Changed, Renamed, Deleted)
    /// </summary>
    public WatcherChangeTypes ChangeType { get; set; }

    /// <summary>
    /// When the change was detected
    /// </summary>
    public DateTime DetectedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// File size in bytes (0 for deleted files)
    /// </summary>
    public long FileSize { get; set; }

    public FileOperation Operation { get; set; } = FileOperation.Upload;

    /// <summary>
    /// Private copy taken at batch start; every target is sent these bytes, never the live source.
    /// </summary>
    public string? SnapshotPath { get; set; }

    /// <summary>
    /// Lower-case hex md5 of the snapshot; null for a delete.
    /// </summary>
    public string? Md5 { get; set; }

    /// <summary>
    /// The source's mtime when it was snapshotted; null for a delete.
    /// </summary>
    public DateTime? LastWriteUtc { get; set; }

    public override string ToString() =>
        $"{ChangeType}/{Operation}: {RelativePath} ({FileSize:N0} bytes)";
}
