namespace KTPFileDistributor.Models;

/// <summary>A (target, path) pair in the retry queue, with how often and since when it has failed.</summary>
public sealed record RetryPair(string Server, string Path, FileOperation Operation,
    int Failures = 0, DateTime FirstFailedUtc = default);

/// <summary>
/// Result of distributing a file to a single server
/// </summary>
public class ServerUploadResult
{
    public string ServerName { get; set; } = string.Empty;
    public bool Success { get; set; }

    /// <summary>True when every file in the batch was filtered out for this server -- no connection was attempted, so Duration stays zero.</summary>
    public bool Skipped { get; set; }
    public string? ErrorMessage { get; set; }
    public TimeSpan Duration { get; set; }

    /// <summary>Paths this server was given in the batch, after its filter.</summary>
    public List<string> Files { get; set; } = new();

    /// <summary>Paths that did not land on this server; every given path when the whole server failed.</summary>
    public List<string> FailedFiles { get; set; } = new();
}

/// <summary>
/// Result of distributing a batch of files to all servers
/// </summary>
public class DistributionResult
{
    public DateTime StartedAt { get; set; } = DateTime.UtcNow;
    public DateTime CompletedAt { get; set; }
    public TimeSpan TotalDuration => CompletedAt - StartedAt;

    /// <summary>
    /// Files that were distributed
    /// </summary>
    public List<FileChangeEvent> Files { get; set; } = new();

    /// <summary>
    /// Files left out of this batch because they changed while being snapshotted. Their
    /// later writes raise new watcher events, so they go out in a following batch.
    /// </summary>
    public List<FileChangeEvent> Deferred { get; set; } = new();

    /// <summary>
    /// Files that could not be snapshotted at all (read error, disk full), with the reason. One that
    /// still exists goes to the retry queue for every target that accepts it.
    /// </summary>
    public List<(FileChangeEvent File, string Error)> SnapshotFailures { get; set; } = new();

    public int DeleteCount => Files.Count(f => f.Operation == FileOperation.Delete);

    /// <summary>Deletes taken out of this batch and held, with when each will apply.</summary>
    public List<(string Path, DateTime DueUtc)> HeldDeletes { get; set; } = new();

    /// <summary>Held deletes no enabled target receives, so they will delete nothing.</summary>
    public List<string> NoTargetHolds { get; set; } = new();

    /// <summary>Held deletes cancelled because the file came back.</summary>
    public List<string> CancelledHolds { get; set; } = new();

    /// <summary>"change", "retry", "hold-release" or "resend".</summary>
    public string Kind { get; set; } = "change";

    /// <summary>
    /// Changed events with no byte change since the last send (or since the service started, for a
    /// path never sent), so nothing was sent for them. Not a statement of what a target holds now.
    /// </summary>
    public List<string> Unchanged { get; set; } = new();

    /// <summary>Retry pairs that failed in this batch and had not been alerted before.</summary>
    public List<RetryPair> RetryFirstFailures { get; set; } = new();

    /// <summary>Alerted retry pairs that landed in this batch.</summary>
    public List<RetryPair> RetryRecovered { get; set; } = new();

    /// <summary>
    /// Results per server
    /// </summary>
    public List<ServerUploadResult> ServerResults { get; set; } = new();

    /// <summary>
    /// Number of successful server uploads
    /// </summary>
    public int SuccessCount => ServerResults.Count(r => r.Success);

    /// <summary>
    /// Number of failed server uploads
    /// </summary>
    public int FailureCount => ServerResults.Count(r => !r.Success);

    /// <summary>
    /// Servers whose filter excluded every file in the batch -- never connected to, not a failure
    /// </summary>
    public int SkippedCount => ServerResults.Count(r => r.Skipped);

    /// <summary>
    /// Servers that actually received a file, as opposed to a filtered-out skip
    /// </summary>
    public int UploadedCount => ServerResults.Count(r => r.Success && !r.Skipped);

    /// <summary>
    /// Total number of servers
    /// </summary>
    public int TotalServers => ServerResults.Count;

    /// <summary>
    /// Whether all servers were updated successfully (a skip counts as successful, not a failure)
    /// </summary>
    public bool AllSuccessful => ServerResults.All(r => r.Success);

    /// <summary>
    /// Total bytes transferred (whole-batch size * servers that actually uploaded). A fully-skipped
    /// server no longer counts here, but a server whose filter drops only PART of the batch still
    /// bills for the whole batch, not just the files it received -- a separate, pre-existing gap
    /// this doesn't close.
    /// </summary>
    public long TotalBytesTransferred =>
        Files.Where(f => f.Operation == FileOperation.Upload).Sum(f => f.FileSize) * UploadedCount;

    public string GetSummary()
    {
        var fileList = string.Join(", ", Files.Select(f => Path.GetFileName(f.RelativePath)));
        var skipped = SkippedCount > 0 ? $", {SkippedCount} skipped" : "";
        return $"{Files.Count} file(s) [{fileList}] -> {SuccessCount}/{TotalServers} servers{skipped} in {TotalDuration.TotalSeconds:F1}s";
    }
}
