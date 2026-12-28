using KTPFileDistributor.Config;
using KTPFileDistributor.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KTPFileDistributor.Services;

/// <summary>
/// Applies held deletes when their hold runs out, retries (target, path) pairs that did not
/// land, and carries out `--resend` requests. All go through the distributor's batch gate, so
/// none overlaps a live batch.
/// </summary>
public class DeferredWorkService : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(30);

    private readonly ILogger<DeferredWorkService> _logger;
    private readonly AppSettings _settings;
    private readonly SftpDistributorService _distributor;
    private readonly DiscordNotificationService _discord;
    private DateTime _nextRetryUtc;
    private readonly HashSet<string> _resendsDone = new(StringComparer.Ordinal);

    public DeferredWorkService(
        ILogger<DeferredWorkService> logger,
        IOptions<AppSettings> settings,
        SftpDistributorService distributor,
        DiscordNotificationService discord)
    {
        _logger = logger;
        _settings = settings.Value;
        _distributor = distributor;
        _discord = discord;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var holds = _distributor.Holds.All();
        if (holds.Count > 0)
        {
            _logger.LogWarning("{Count} held delete(s) carried over from before the restart", holds.Count);
            await WarnAsync(holds, stoppingToken);
        }
        if (_distributor.Retries.Count > 0)
            _logger.LogWarning("{Count} failed (target, path) pair(s) waiting to be retried", _distributor.Retries.Count);

        _nextRetryUtc = DateTime.UtcNow + RetryInterval;

        using var timer = new PeriodicTimer(Tick);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await ReleaseDueHoldsAsync(DateTime.UtcNow, stoppingToken);
                    await WarnAgainAsync(stoppingToken);
                    await ProcessResendRequestsAsync(stoppingToken);
                    if (_settings.RetryIntervalMinutes > 0 && DateTime.UtcNow >= _nextRetryUtc)
                    {
                        _nextRetryUtc = DateTime.UtcNow + RetryInterval;
                        await RetryFailedAsync(stoppingToken);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Deferred work pass failed");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private TimeSpan RetryInterval => TimeSpan.FromMinutes(Math.Max(1, _settings.RetryIntervalMinutes));

    // An unannounced hold's own due time has not started, so the message shows when it would be due.
    private Task<bool> WarnAsync(IReadOnlyList<DeleteHoldStore.Hold> holds, CancellationToken cancellationToken)
    {
        var due = DateTime.UtcNow.AddMinutes(_settings.DeleteHoldMinutes);
        return _distributor.WarnAsync(holds, () => _discord.NotifyDeleteHoldAsync(
            holds.Select(h => (h.Path, h.AnnouncedAtUtc == null ? due : h.DueUtc)).ToList(),
            Array.Empty<string>(), cancellationToken,
            holds.Where(h => !_distributor.AnyTargetReceives(h.Path)).Select(h => h.Path).ToList()));
    }

    /// <summary>Posts the warning again for each held delete Discord has not accepted one for.</summary>
    internal async Task WarnAgainAsync(CancellationToken cancellationToken)
    {
        var waiting = _distributor.AwaitingWarning();
        if (waiting.Count > 0)
            await WarnAsync(waiting, cancellationToken);
    }

    internal sealed record HoldRelease(List<string> Released, List<string> CameBack, List<string> NoTarget);

    internal async Task<HoldRelease> ReleaseDueHoldsAsync(DateTime nowUtc, CancellationToken cancellationToken)
    {
        // Left in the store until the batch has recorded its outcome: a restart or failure before
        // then repeats the release, and a target that missed the delete is in the retry queue.
        // One nobody was warned about stays held, unless its file is back and it only needs cancelling.
        var due = _distributor.Holds.Due(nowUtc)
            .Where(h => _distributor.MayApply(h) || File.Exists(Path.Combine(_settings.WatchDirectory, h.Path)))
            .ToList();
        if (due.Count == 0)
            return new HoldRelease(new(), new(), new());

        var byPath = due.ToDictionary(h => h.Path);
        var events = due.Select(h => new FileChangeEvent
        {
            FullPath = Path.Combine(_settings.WatchDirectory, h.Path),
            RelativePath = h.Path,
            ChangeType = WatcherChangeTypes.Deleted,
            DetectedAt = h.HeldAtUtc
        }).ToList();

        // A file that came back is not uploaded here; its own events do that. A hold cancelled and
        // placed again while this waited for the batch gate is not due yet.
        var result = await _distributor.DistributeAsync(events, cancellationToken, new DistributeOptions
        {
            Kind = "hold-release",
            HoldDeletes = false,
            Include = (_, f) => f.Operation == FileOperation.Delete
                && byPath.TryGetValue(f.RelativePath, out var h) && _distributor.Holds.IsCurrent(h)
                && _distributor.MayApply(h)
        });

        var current = due.Where(h => _distributor.Holds.IsCurrent(h) && _distributor.MayApply(h)).ToList();
        IReadOnlyList<DeleteHoldStore.Hold> released;
        try
        {
            released = _distributor.Holds.Remove(current);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Removed in memory only; after a restart they are released again, and a delete of a
            // file already gone is a no-op.
            released = current;
            _logger.LogError(ex, "Could not save the delete holds after releasing them");
        }

        // This batch cancels the hold of a file that is back; one an earlier batch cancelled was
        // reported there.
        var sent = result.Files.Select(f => f.RelativePath).ToHashSet(StringComparer.Ordinal);
        var unsent = released.Select(h => h.Path).Where(p => !sent.Contains(p)).ToList();
        var cameBack = result.CancelledHolds.Where(byPath.ContainsKey)
            .Union(unsent.Where(p => File.Exists(Path.Combine(_settings.WatchDirectory, p))))
            .ToList();
        var noTarget = unsent.Except(cameBack).Where(p => !_distributor.AnyTargetReceives(p)).ToList();

        if (cameBack.Count > 0)
            _logger.LogWarning("Held delete(s) not applied, the file is back: {Paths}", string.Join(", ", cameBack));
        if (noTarget.Count > 0)
            _logger.LogInformation("Held delete(s) released with nothing sent, no target receives the path: {Paths}",
                string.Join(", ", noTarget));
        await _discord.NotifyDeleteHoldAsync(Array.Empty<(string, DateTime)>(), cameBack, cancellationToken, noTarget);

        if (result.Files.Count > 0)
            await _discord.NotifyDistributionResultAsync(result, cancellationToken);

        return new HoldRelease(released.Select(h => h.Path).ToList(), cameBack, noTarget);
    }

    internal sealed record RetryPass(DistributionResult? Result, List<RetryPair> DroppedAfterAlert);

    internal async Task<RetryPass> RetryFailedAsync(CancellationToken cancellationToken)
    {
        var servers = _distributor.Servers.ToDictionary(s => s.Name);
        var dropped = new List<RetryQueue.Entry>();

        var gone = _distributor.Retries.Drop(e => !servers.ContainsKey(e.Server));
        if (gone.Count > 0)
            _logger.LogWarning("Dropped {Count} retry pair(s) for targets no longer configured", gone.Count);
        dropped.AddRange(gone);

        // A path its target no longer accepts can never land there; the server filter drops it
        // before sending, so without this it would be retried for ever.
        var filtered = _distributor.Retries.Drop(e =>
            !servers[e.Server].Accepts(e.Path) || !PatternMatcher.MatchesWatchPatterns(e.Path, _settings.WatchPatterns));
        if (filtered.Count > 0)
            _logger.LogWarning("Dropped {Count} retry pair(s) whose path is now filtered out for that target", filtered.Count);
        dropped.AddRange(filtered);

        // A pair a later event has overtaken (the local file now calls for the other operation)
        // is dropped: that event owns the path.
        var overtaken = _distributor.Retries.Drop(e =>
            File.Exists(Path.Combine(_settings.WatchDirectory, e.Path)) != (e.Operation == FileOperation.Upload));
        if (overtaken.Count > 0)
            _logger.LogInformation("Dropped {Count} retry pair(s) a later change has overtaken", overtaken.Count);
        dropped.AddRange(overtaken);

        var droppedAfterAlert = dropped.Where(e => e.Alerted).Select(e => e.ToPair()).ToList();

        var pending = _distributor.Retries.All();
        DistributionResult? result = null;
        if (pending.Count > 0)
        {
            _logger.LogInformation("Retrying {Count} failed (target, path) pair(s)", pending.Count);

            var events = pending.Select(e => e.Path).Distinct().Select(path => new FileChangeEvent
            {
                FullPath = Path.Combine(_settings.WatchDirectory, path),
                RelativePath = path,
                // A retried delete must still read as a delete when the file is still gone.
                ChangeType = pending.Any(e => e.Path == path && e.Operation == FileOperation.Delete)
                    ? WatcherChangeTypes.Deleted
                    : WatcherChangeTypes.Changed
            }).ToList();

            // Only the pairs that failed, and only while the local file still calls for the same operation.
            result = await _distributor.DistributeAsync(events, cancellationToken, new DistributeOptions
            {
                Kind = "retry",
                HoldDeletes = false,
                Include = (server, f) => _distributor.Retries.Contains(server.Name, f.RelativePath, f.Operation)
            });
        }

        // Every pass is in the journal; Discord hears only about state changes.
        await _discord.NotifyRetryStateAsync(
            result?.RetryFirstFailures ?? new List<RetryPair>(),
            result?.RetryRecovered ?? new List<RetryPair>(),
            droppedAfterAlert, Math.Max(1, _settings.RetryIntervalMinutes), cancellationToken);

        return new RetryPass(result, droppedAfterAlert);
    }

    /// <summary>
    /// Sends what each `--resend` request names, whether or not the targets already hold it. The
    /// request file is removed only after its batch, so a restart mid-send repeats it.
    /// </summary>
    internal async Task<int> ProcessResendRequestsAsync(CancellationToken cancellationToken)
    {
        var handled = 0;
        foreach (var file in ResendCommand.Pending(_distributor.StateDirectory).Where(f => !_resendsDone.Contains(f)))
        {
            var request = ResendCommand.Read(file);
            var prefix = request == null ? "" : ResendCommand.Normalize(request.Prefix);
            if (prefix.Length == 0)
            {
                _logger.LogError("Resend request {File} is unreadable or names no prefix; removed", file);
                TryDelete(file);
                continue;
            }

            var paths = VerifyCommand.LocalFiles(_settings, prefix);
            _logger.LogWarning("Resend requested for '{Prefix}': {Count} file(s)", prefix, paths.Count);
            if (paths.Count > 0)
            {
                var events = paths.Select(p => new FileChangeEvent
                {
                    FullPath = Path.Combine(_settings.WatchDirectory, p),
                    RelativePath = p,
                    ChangeType = WatcherChangeTypes.Changed
                }).ToList();

                var result = await _distributor.DistributeAsync(events, cancellationToken, new DistributeOptions
                {
                    Kind = "resend",
                    AnnounceHolds = r => _discord.NotifyDeleteHoldAsync(r.HeldDeletes, r.CancelledHolds, cancellationToken,
                        r.NoTargetHolds)
                });
                if (result.Files.Count > 0 || result.SnapshotFailures.Count > 0)
                    await _discord.NotifyDistributionResultAsync(result, cancellationToken);
            }

            TryDelete(file);
            _resendsDone.Add(file);
            handled++;
        }
        return handled;
    }

    private void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Could not remove resend request {File}; it is skipped until the next restart", file);
        }
    }
}
