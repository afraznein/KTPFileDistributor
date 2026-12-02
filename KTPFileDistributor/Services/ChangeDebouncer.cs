using System.Collections.Concurrent;
using KTPFileDistributor.Models;
using Microsoft.Extensions.Logging;

namespace KTPFileDistributor.Services;

/// <summary>
/// Debounces file change events to batch them together
/// Waits for a quiet period before triggering distribution
/// </summary>
public class ChangeDebouncer : IDisposable
{
    private readonly ILogger<ChangeDebouncer> _logger;
    private readonly int _debounceDelayMs;
    private readonly ConcurrentDictionary<string, FileChangeEvent> _pendingChanges = new();
    private readonly object _timerLock = new();
    private Timer? _debounceTimer;
    private volatile bool _disposed;

    public event Func<IReadOnlyList<FileChangeEvent>, Task>? OnBatchReady;

    public ChangeDebouncer(ILogger<ChangeDebouncer> logger, int debounceDelayMs = 5000)
    {
        _logger = logger;
        _debounceDelayMs = debounceDelayMs;
    }

    /// <summary>
    /// Add a file change event to the pending batch
    /// </summary>
    public void AddChange(FileChangeEvent change)
    {
        if (_disposed)
        {
            _logger.LogWarning("Change to {Path} arrived after stop; NOT sent", change.RelativePath);
            return;
        }

        // Use relative path as key to deduplicate changes to the same file
        _pendingChanges.AddOrUpdate(
            change.RelativePath,
            change,
            (_, existing) =>
            {
                // Keep the latest change type, but preserve earliest detection time
                return new FileChangeEvent
                {
                    FullPath = change.FullPath,
                    RelativePath = change.RelativePath,
                    ChangeType = change.ChangeType,
                    DetectedAt = existing.DetectedAt,
                    FileSize = change.FileSize
                };
            });

        _logger.LogDebug("Queued change: {Change}, pending: {Count}", change, _pendingChanges.Count);

        // Reset the debounce timer
        ResetTimer();
    }

    private void ResetTimer()
    {
        lock (_timerLock)
        {
            _debounceTimer?.Dispose();
            _debounceTimer = new Timer(OnTimerElapsed, null, _debounceDelayMs, Timeout.Infinite);
        }
    }

    // Timer callback must be sync — fire-and-forget the async work with explicit exception handling
    // to prevent unobserved exceptions from crashing the process
    private void OnTimerElapsed(object? state)
    {
        _ = OnTimerElapsedAsync();
    }

    private async Task OnTimerElapsedAsync()
    {
        try
        {
            if (_disposed || _pendingChanges.IsEmpty)
                return;

            // Snapshot and clear pending changes
            var changes = new List<FileChangeEvent>();
            foreach (var key in _pendingChanges.Keys.ToList())
            {
                if (_pendingChanges.TryRemove(key, out var change))
                {
                    changes.Add(change);
                }
            }

            if (changes.Count == 0)
                return;

            _logger.LogInformation("Debounce complete. Processing {Count} file change(s)", changes.Count);

            if (OnBatchReady != null)
            {
                await OnBatchReady.Invoke(changes);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing debounced batch");
        }
    }


    /// <summary>
    /// Stops the timer and returns whatever was still waiting for the quiet period.
    /// </summary>
    public IReadOnlyList<FileChangeEvent> StopAndDrain()
    {
        Dispose();

        var drained = new List<FileChangeEvent>();
        foreach (var key in _pendingChanges.Keys.ToList())
        {
            if (_pendingChanges.TryRemove(key, out var change))
                drained.Add(change);
        }
        return drained;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        lock (_timerLock)
        {
            _debounceTimer?.Dispose();
            _debounceTimer = null;
        }
    }
}
