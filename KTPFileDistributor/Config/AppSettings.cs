namespace KTPFileDistributor.Config;

/// <summary>
/// Application configuration settings
/// </summary>
public class AppSettings
{
    /// <summary>
    /// Directory to watch for file changes
    /// </summary>
    public string WatchDirectory { get; set; } = "/srv/ktp/sync";

    /// <summary>
    /// File patterns to watch (e.g., "*.amxx", "*.bsp", "*.cfg"). Empty = watch all files.
    /// Default MUST stay empty, not "*.*": configuration binding to a List&lt;T&gt; property
    /// ADDS configured items onto whatever the default already holds rather than replacing
    /// it, so a non-empty default here silently survives every configured value and every
    /// deployment ends up watching every file regardless of WatchPatterns.
    /// </summary>
    public List<string> WatchPatterns { get; set; } = new();

    /// <summary>
    /// Debounce delay in milliseconds - wait this long after last change before distributing
    /// </summary>
    public int DebounceDelayMs { get; set; } = 5000;

    /// <summary>
    /// Maximum concurrent SFTP connections
    /// </summary>
    public int MaxConcurrentUploads { get; set; } = 5;

    /// <summary>
    /// Retry count for failed uploads
    /// </summary>
    public int UploadRetryCount { get; set; } = 3;

    /// <summary>
    /// Delay between retries in milliseconds
    /// </summary>
    public int RetryDelayMs { get; set; } = 2000;

    /// <summary>
    /// SFTP connection timeout in seconds
    /// </summary>
    public int ConnectionTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// Whether to watch subdirectories
    /// </summary>
    public bool IncludeSubdirectories { get; set; } = true;

    /// <summary>
    /// Watcher event buffer in bytes (framework default 8 KB). On Linux the kernel queue
    /// (fs.inotify.max_queued_events) is the other limit; events lost either way are not recovered.
    /// </summary>
    public int WatcherBufferSize { get; set; } = 64 * 1024;

    /// <summary>
    /// When a directory is created in or moved into the watch tree, queue the matching files
    /// already in it. inotify reports only the directory, so without this a moved-in directory
    /// distributes nothing. A directory renamed inside the tree is not enumerated.
    /// </summary>
    public bool EnumerateNewDirectories { get; set; } = true;

    /// <summary>
    /// Where each batch's private snapshot is written. Empty uses the system temp directory.
    /// Must be outside the watch tree, or the snapshot would itself be distributed.
    /// </summary>
    public string SnapshotDirectory { get; set; } = string.Empty;

    /// <summary>
    /// Refuse to connect to a target that has no HostKeySha256 configured. Off by default so a
    /// servers.json without fingerprints keeps working; each unpinned target logs the key it saw.
    /// </summary>
    public bool RequireHostKeys { get; set; }
}

/// <summary>
/// Discord notification settings
/// </summary>
public class DiscordSettings
{
    /// <summary>
    /// Discord relay URL (e.g., "https://your-relay.run.app/reply")
    /// </summary>
    public string RelayUrl { get; set; } = string.Empty;

    /// <summary>
    /// Shared secret for relay authentication
    /// </summary>
    public string AuthSecret { get; set; } = string.Empty;

    /// <summary>
    /// Primary channel ID to post notifications to
    /// </summary>
    public string ChannelId { get; set; } = string.Empty;

    /// <summary>
    /// Additional channel IDs to also post notifications to (for multi-server support)
    /// </summary>
    public List<string> AdditionalChannelIds { get; set; } = new();

    /// <summary>
    /// Whether Discord notifications are enabled
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Whether to send notifications for successful distributions
    /// </summary>
    public bool NotifyOnSuccess { get; set; } = true;

    /// <summary>
    /// Whether to send notifications for failed distributions
    /// </summary>
    public bool NotifyOnFailure { get; set; } = true;

    /// <summary>
    /// Get all channel IDs (primary + additional)
    /// </summary>
    public IEnumerable<string> GetAllChannelIds()
    {
        if (!string.IsNullOrEmpty(ChannelId))
            yield return ChannelId;

        foreach (var id in AdditionalChannelIds.Where(id => !string.IsNullOrEmpty(id)))
            yield return id;
    }
}
