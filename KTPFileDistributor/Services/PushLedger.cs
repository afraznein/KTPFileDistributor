using System.Text.Json;
using KTPFileDistributor.Models;

namespace KTPFileDistributor.Services;

/// <summary>
/// One JSON line per batch: what was sent, the md5 of the exact bytes, and where it landed.
/// It answers "what changed on the fleet, and when" without sweeping every host.
/// </summary>
public class PushLedger
{
    private static readonly JsonSerializerOptions LineJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly string _file;
    private readonly object _lock = new();
    private string? _lastFailedRetry;

    public PushLedger(string file) => _file = file;

    public string FilePath => _file;

    public static string ToLine(DistributionResult result) => JsonSerializer.Serialize(new
    {
        time = result.CompletedAt == default ? DateTime.UtcNow : result.CompletedAt,
        startedAt = result.StartedAt,
        kind = result.Kind,
        files = result.Files.Select(f => new
        {
            path = f.RelativePath,
            op = f.Operation == FileOperation.Delete ? "delete" : "upload",
            md5 = f.Md5,
            size = f.Operation == FileOperation.Delete ? (long?)null : f.FileSize
        }),
        heldDeletes = result.HeldDeletes.Select(h => new { path = h.Path, dueUtc = h.DueUtc }),
        noTargetHolds = result.NoTargetHolds,
        cancelledHolds = result.CancelledHolds,
        unchanged = result.Unchanged,
        deferred = result.Deferred.Select(f => f.RelativePath),
        snapshotFailures = result.SnapshotFailures.Select(f => new { path = f.File.RelativePath, error = f.Error }),
        targets = result.ServerResults.Select(s => new
        {
            name = s.ServerName,
            result = s.Skipped ? "skipped" : s.Success ? "ok" : "failed",
            failedFiles = s.FailedFiles,
            error = s.ErrorMessage
        })
    }, LineJson);

    /// <summary>
    /// Appends the batch's line. A retry pass that landed nothing and repeats the line before it is
    /// left out: with a host down for days those would be most of the file.
    /// </summary>
    public void Append(DistributionResult result)
    {
        var line = ToLine(result) + "\n";
        var failedRetry = FailedRetry(result);
        lock (_lock)
        {
            if (failedRetry != null && failedRetry == _lastFailedRetry)
                return;
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.AppendAllText(_file, line);
            _lastFailedRetry = failedRetry;
        }
    }

    /// <returns>What failed and how, for a retry pass where nothing landed; otherwise null.</returns>
    private static string? FailedRetry(DistributionResult r)
    {
        if (r.Kind != "retry" || r.CancelledHolds.Count > 0
            || r.ServerResults.Any(s => s.Files.Except(s.FailedFiles).Any()))
            return null;
        return JsonSerializer.Serialize(new
        {
            files = r.Files.Select(f => new { f.RelativePath, f.Operation, f.Md5 }).OrderBy(f => f.RelativePath, StringComparer.Ordinal),
            unread = r.SnapshotFailures.Select(f => new { f.File.RelativePath, f.Error }),
            deferred = r.Deferred.Select(f => f.RelativePath),
            targets = r.ServerResults.Select(s => new { s.ServerName, failed = s.FailedFiles.Order(StringComparer.Ordinal), s.ErrorMessage })
        });
    }
}
