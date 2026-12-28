using Microsoft.Extensions.Configuration;

namespace KTPFileDistributor.Config;

/// <summary>
/// Application configuration settings
/// </summary>
public class AppSettings
{
    /// <summary>
    /// The settings the installed service runs with, whatever the current directory. The host
    /// builder reads appsettings.json from the current directory, which for a command typed at
    /// a shell is not the install directory.
    /// </summary>
    public static AppSettings LoadFromInstallDirectory(string installDirectory) =>
        new ConfigurationBuilder()
            .SetBasePath(installDirectory)
            .AddJsonFile("appsettings.json", optional: true)
            .AddEnvironmentVariables()
            .Build()
            .GetSection("AppSettings").Get<AppSettings>() ?? new AppSettings();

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
    /// Most targets transferring at once. Connecting is not limited, so a host that is down
    /// waits out its timeout without holding a slot.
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
    /// Send nothing to a target that has no HostKeySha256 configured. The refusal names the key it
    /// offered, and the other targets are not affected. Off accepts any key from an unpinned target.
    /// </summary>
    public bool RequireHostKeys { get; set; } = true;

    /// <summary>
    /// Where the push ledger, retry queue and held deletes are kept. Empty means the install
    /// dir's logs/ folder, which the unit already makes writable. Must be outside the watch tree.
    /// </summary>
    public string StateDirectory { get; set; } = string.Empty;

    /// <summary>
    /// Append one JSON line per batch (paths, operations, md5 of the bytes sent, per-target
    /// result) to push-ledger.jsonl in StateDirectory.
    /// </summary>
    public bool PushLedgerEnabled { get; set; } = true;

    /// <summary>
    /// How often failed (target, path) pairs are retried. 0 turns the retry queue off.
    /// </summary>
    public int RetryIntervalMinutes { get; set; } = 5;

    /// <summary>
    /// How long a delete (renames included) is held after Discord accepted its warning, before it
    /// is applied. Without that it waits. The delete is cancelled if the file comes back.
    /// 0 applies deletes at once, without a warning.
    /// </summary>
    public int DeleteHoldMinutes { get; set; } = 10;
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
