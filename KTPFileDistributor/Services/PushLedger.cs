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

    public void Append(DistributionResult result)
    {
        var line = ToLine(result) + "\n";
        lock (_lock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.AppendAllText(_file, line);
        }
    }
}
