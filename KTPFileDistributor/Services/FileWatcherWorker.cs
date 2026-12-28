using KTPFileDistributor.Config;
using KTPFileDistributor.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KTPFileDistributor.Services;

/// <summary>
/// Background worker that watches for file changes and triggers distribution
/// </summary>
public class FileWatcherWorker : BackgroundService
{
    private readonly ILogger<FileWatcherWorker> _logger;
    private readonly AppSettings _settings;
    private readonly List<ServerConfig> _servers;
    private readonly SftpDistributorService _distributor;
    private readonly DiscordNotificationService _discord;
    private readonly ChangeDebouncer _debouncer;
    private FileSystemWatcher? _watcher;
    private DateTime _lastWatcherAlert = DateTime.MinValue;

    public FileWatcherWorker(
        ILogger<FileWatcherWorker> logger,
        IOptions<AppSettings> settings,
        IOptions<List<ServerConfig>> servers,
        SftpDistributorService distributor,
        DiscordNotificationService discord,
        ILogger<ChangeDebouncer> debouncerLogger)
    {
        _logger = logger;
        _settings = settings.Value;
        _servers = servers.Value;
        _distributor = distributor;
        _discord = discord;
        _debouncer = new ChangeDebouncer(debouncerLogger, _settings.DebounceDelayMs);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("KTP File Distributor starting...");
        _logger.LogInformation("Watch directory: {Directory}", _settings.WatchDirectory);
        _logger.LogInformation("Patterns: {Patterns}", string.Join(", ", _settings.WatchPatterns));
        WarnOnUnsupportedPatterns("(global)", "WatchPatterns", _settings.WatchPatterns);

        var enabledServers = _servers.Where(s => s.Enabled).ToList();
        _logger.LogInformation("Target servers: {Count} ({Servers})",
            enabledServers.Count, string.Join(", ", enabledServers.Select(s => s.Name)));

        // Information, not Debug: previously the only signal a filter had even loaded was
        // reading servers.json yourself, so a typo'd key failed open with no visible trace.
        foreach (var server in enabledServers)
        {
            // Can be null (an explicit `"excludePatterns": null`), same as ServerConfig.Accepts
            // already tolerates; PatternMatcher's helpers handle that the same way.
            _logger.LogInformation(
                "  {Server}: include=[{Include}] exclude=[{Exclude}]",
                server.Name,
                PatternMatcher.DescribeForLog(server.IncludePatterns, "(all)"),
                PatternMatcher.DescribeForLog(server.ExcludePatterns, "(none)"));

            WarnOnUnsupportedPatterns(server.Name, "includePatterns", server.IncludePatterns);
            WarnOnUnsupportedPatterns(server.Name, "excludePatterns", server.ExcludePatterns);
            if (_settings.RequireHostKeys && HostKeyPolicy.Normalize(server.HostKeySha256).Length == 0)
                _logger.LogError("{Server} has no hostKeySha256, so NOTHING will be sent to it; the others are not affected",
                    server.Name);
        }
        if (_settings.DeleteHoldMinutes > 0 && !_discord.CanSend)
            _logger.LogError("Discord notifications are off or not configured, so held deletes will never be applied: "
                + "nobody can be warned. Configure Discord, or set DeleteHoldMinutes to 0 to delete without a warning");

        // Validate watch directory
        if (!Directory.Exists(_settings.WatchDirectory))
        {
            _logger.LogError("Watch directory does not exist: {Directory}", _settings.WatchDirectory);
            _logger.LogInformation("Creating watch directory...");
            try
            {
                Directory.CreateDirectory(_settings.WatchDirectory);
            }
            catch (Exception ex)
            {
                _logger.LogCritical(ex, "Failed to create watch directory");
                return;
            }
        }

        // Wire up debouncer to distributor
        _debouncer.OnBatchReady += async changes =>
        {
            await ProcessChangesAsync(changes, stoppingToken);
        };

        // Before the watcher, so no event can arrive ahead of it.
        var baselined = _distributor.CaptureBaseline();
        _logger.LogInformation("Recorded size and mtime of {Count} watched file(s); a chmod or chown of one "
            + "does not resend it", baselined);

        // Set up file watcher
        SetupFileWatcher();

        // Send startup notification
        await _discord.NotifyStartupAsync(
            _settings.WatchDirectory,
            enabledServers.Count,
            stoppingToken);

        _logger.LogInformation("File watcher started. Waiting for changes...");

        // Keep running until cancelled
        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Shutdown requested");
        }
    }

    internal FileSystemWatcher? Watcher => _watcher;

    internal void SetupFileWatcher()
    {
        _watcher = new FileSystemWatcher(_settings.WatchDirectory)
        {
            IncludeSubdirectories = _settings.IncludeSubdirectories,
            InternalBufferSize = _settings.WatcherBufferSize,
            NotifyFilter = NotifyFilters.LastWrite
                         | NotifyFilters.FileName
                         | NotifyFilters.DirectoryName
                         | NotifyFilters.Size
        };

        _watcher.Created += OnFileChanged;
        _watcher.Changed += OnFileChanged;
        _watcher.Renamed += OnFileRenamed;
        _watcher.Deleted += OnFileChanged;
        _watcher.Error += OnWatcherError;

        _watcher.EnableRaisingEvents = true;
    }

    private void OnFileChanged(object sender, FileSystemEventArgs e)
    {
        if (Directory.Exists(e.FullPath))
        {
            if (e.ChangeType == WatcherChangeTypes.Created)
                QueueDirectoryContents(e.FullPath);
            return;
        }

        // Check if file matches any of our patterns
        if (!MatchesPattern(e.Name ?? ""))
            return;

        var change = new FileChangeEvent
        {
            FullPath = e.FullPath,
            RelativePath = GetRelativePath(e.FullPath),
            ChangeType = e.ChangeType,
            DetectedAt = DateTime.UtcNow,
            FileSize = GetFileSize(e.FullPath)
        };

        _logger.LogInformation("File {ChangeType}: {Path}", e.ChangeType, change.RelativePath);
        _debouncer.AddChange(change);
    }

    private void OnFileRenamed(object sender, RenamedEventArgs e)
    {
        // A directory renamed inside the tree is not enumerated: renaming to park it would push
        // a duplicate tree everywhere. Its files stay on every host under the old path.
        if (Directory.Exists(e.FullPath))
        {
            _logger.LogWarning("Directory renamed {Old} -> {New}; nothing distributed or deleted for it",
                GetRelativePath(e.OldFullPath), GetRelativePath(e.FullPath));
            return;
        }

        var newMatches = MatchesPattern(e.Name ?? "");
        var oldMatches = MatchesPattern(e.OldName ?? "");

        if (!newMatches && !oldMatches)
            return;

        _logger.LogInformation("File Renamed: {OldPath} -> {NewPath}",
            GetRelativePath(e.OldFullPath), GetRelativePath(e.FullPath));

        // Distribute the file under its new name.
        if (newMatches)
        {
            _debouncer.AddChange(new FileChangeEvent
            {
                FullPath = e.FullPath,
                RelativePath = GetRelativePath(e.FullPath),
                ChangeType = WatcherChangeTypes.Renamed,
                DetectedAt = DateTime.UtcNow,
                FileSize = GetFileSize(e.FullPath)
            });
        }

        // Remove the old remote copy. Without this the rename leaves the old
        // filename on every fleet server and FastDL forever — the debouncer
        // keys on RelativePath, so the old name never picks up a delete on its
        // own. Also covers a rename to a non-watched name (only the delete fires).
        if (oldMatches)
        {
            _debouncer.AddChange(new FileChangeEvent
            {
                FullPath = e.OldFullPath,
                RelativePath = GetRelativePath(e.OldFullPath),
                ChangeType = WatcherChangeTypes.Deleted,
                DetectedAt = DateTime.UtcNow,
                FileSize = 0
            });
        }
    }

    /// <summary>
    /// inotify reports a directory moved in from outside the tree as one Created event, with
    /// nothing for the files inside it.
    /// </summary>
    private void QueueDirectoryContents(string directory)
    {
        if (!_settings.EnumerateNewDirectories || !_settings.IncludeSubdirectories)
            return;

        var queued = 0;
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                var relative = GetRelativePath(path);
                if (!MatchesPattern(relative))
                    continue;

                _debouncer.AddChange(new FileChangeEvent
                {
                    FullPath = path,
                    RelativePath = relative,
                    ChangeType = WatcherChangeTypes.Created,
                    DetectedAt = DateTime.UtcNow,
                    FileSize = GetFileSize(path)
                });
                queued++;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Could not enumerate new directory {Dir}; its files were not queued",
                GetRelativePath(directory));
        }

        _logger.LogInformation("Directory {Dir} appeared; queued {Count} matching file(s)",
            GetRelativePath(directory), queued);
    }

    internal void OnWatcherError(object? sender, ErrorEventArgs e)
    {
        var error = e.GetException();
        _logger.LogError(error, "File watcher error; events in this window may be lost");

        // Nothing rescans the tree, so a dropped event means a file that is never sent.
        // Throttled: an overflow storm during a big copy-in would otherwise flood the relay.
        var at = DateTime.UtcNow;
        if (at - _lastWatcherAlert >= TimeSpan.FromMinutes(5))
        {
            _lastWatcherAlert = at;
            _ = _discord.NotifyWatcherErrorAsync(error?.Message ?? "unknown error", at);
        }

        // Only an overflow leaves the watcher unable to go on. Anything else (a subdirectory it
        // cannot watch, say) recurs on every rebuild, and each rebuild is another window of lost events.
        if (error is not InternalBufferOverflowException)
        {
            _logger.LogWarning("Watcher kept running; a directory named in that error may not be watched");
            return;
        }

        try
        {
            _watcher?.Dispose();
            SetupFileWatcher();
            _logger.LogInformation("File watcher restarted");
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "Failed to restart file watcher");
        }
    }

    private async Task ProcessChangesAsync(IReadOnlyList<FileChangeEvent> changes, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Processing {Count} file change(s)", changes.Count);

        try
        {
            var result = await _distributor.DistributeAsync(changes, cancellationToken, new DistributeOptions
            {
                SkipUnchanged = true,
                AnnounceHolds = r => _discord.NotifyDeleteHoldAsync(r.HeldDeletes, r.CancelledHolds, cancellationToken,
                    r.NoTargetHolds)
            });

            if (result.Files.Count == 0 && result.SnapshotFailures.Count == 0)
            {
                _logger.LogInformation("Nothing to send in this batch ({Deferred} deferred)", result.Deferred.Count);
                return;
            }

            if (result.AllSuccessful && result.SnapshotFailures.Count == 0)
            {
                _logger.LogInformation("Distribution successful: {Summary}", result.GetSummary());
            }
            else
            {
                _logger.LogWarning("Distribution partially failed: {Summary}", result.GetSummary());
                foreach (var failure in result.ServerResults.Where(r => !r.Success))
                {
                    _logger.LogWarning("  {Server}: {Error}", failure.ServerName, failure.ErrorMessage);
                }
            }

            await _discord.NotifyDistributionResultAsync(result, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutdown, not a fault. ⚠️ The batch is GONE: ChangeDebouncer cleared
            // _pendingChanges before invoking this, and nothing re-queues -- so the
            // partial application across the fleet has no Discord record either
            // (DistributeAsync throws before it can populate ServerResults).
            _logger.LogInformation("Distribution cancelled by shutdown; batch dropped, partial application not reported");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during distribution");
        }
    }

    private bool MatchesPattern(string fileName) =>
        PatternMatcher.MatchesWatchPatterns(fileName, _settings.WatchPatterns);

    private void WarnOnUnsupportedPatterns(string server, string field, IEnumerable<string>? patterns)
    {
        foreach (var pattern in PatternMatcher.FindUnsupportedShapes(patterns))
        {
            _logger.LogWarning(
                "{Server} {Field} contains {Pattern}, which this matcher treats as a literal " +
                "relative path and will match nothing. Supported shapes: *.ext, *.*, or an exact relative path.",
                server, field, pattern);
        }
    }

    private string GetRelativePath(string fullPath)
    {
        return Path.GetRelativePath(_settings.WatchDirectory, fullPath);
    }

    private static long GetFileSize(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                return new FileInfo(path).Length;
            }
        }
        catch
        {
            // File might be locked or deleted
        }
        return 0;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Stopping file watcher...");

        _watcher?.Dispose();
        var unsent = _debouncer.StopAndDrain();
        if (unsent.Count > 0)
        {
            // Nothing sends from the startup baseline, so these stay unsent until changed or resent.
            _logger.LogWarning("Stopping with {Count} change(s) still in the debounce window, NOT sent: {Paths}",
                unsent.Count, string.Join(", ", unsent.Select(c => c.RelativePath)));
        }

        await _discord.NotifyShutdownAsync(unsent.Select(c => c.RelativePath).ToList(), cancellationToken);
        await base.StopAsync(cancellationToken);
    }
}
