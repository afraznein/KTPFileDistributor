using System.Collections.Concurrent;
using System.Diagnostics;
using KTPFileDistributor.Config;
using KTPFileDistributor.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Renci.SshNet;

namespace KTPFileDistributor.Services;

public sealed class DistributeOptions
{
    public static readonly DistributeOptions Change = new() { SkipUnchanged = true };

    /// <summary>Recorded in the ledger and embed: "change", "retry", "hold-release" or "resend".</summary>
    public string Kind { get; init; } = "change";

    /// <summary>Take deletes out of the batch and hold them. Off for retries and hold releases.</summary>
    public bool HoldDeletes { get; init; } = true;

    /// <summary>
    /// Don't send a Changed event's bytes to a target that already holds them. Only watcher
    /// batches set it; a resend exists to send regardless.
    /// </summary>
    public bool SkipUnchanged { get; init; }

    /// <summary>Further narrows what each server is given, after its own filter.</summary>
    public Func<ServerConfig, FileChangeEvent, bool>? Include { get; init; }

    /// <summary>
    /// Posts the warning for deletes this batch held or cancelled, and says whether Discord accepted
    /// it. Started before anything is sent, so a slow batch does not delay the warning.
    /// </summary>
    public Func<DistributionResult, Task<bool>>? AnnounceHolds { get; init; }
}

/// <summary>
/// Handles SFTP distribution of files to multiple servers in parallel
/// </summary>
public class SftpDistributorService
{
    private readonly ILogger<SftpDistributorService> _logger;
    private readonly AppSettings _settings;
    private readonly List<ServerConfig> _servers;
    private readonly SemaphoreSlim _semaphore;
    private readonly SemaphoreSlim _batchGate = new(1, 1);
    private readonly SftpClientFactory _clients;
    private readonly ConcurrentDictionary<string, (long Size, DateTime LastWriteUtc)> _baseline = new();
    private readonly ConcurrentDictionary<string, byte> _announcing = new();

    public SftpDistributorService(
        ILogger<SftpDistributorService> logger,
        IOptions<AppSettings> settings,
        IOptions<List<ServerConfig>> servers)
    {
        _logger = logger;
        _settings = settings.Value;
        _servers = servers.Value.Where(s => s.Enabled).ToList();
        _semaphore = new SemaphoreSlim(_settings.MaxConcurrentUploads);
        _clients = new SftpClientFactory(logger, _settings);

        StateDirectory = Services.StateDirectory.Resolve(_settings, msg => _logger.LogError("{Message}", msg));
        Action<string> unreadable = msg => _logger.LogError("{Message}", msg);
        Ledger = new PushLedger(Path.Combine(StateDirectory, "push-ledger.jsonl"));
        Retries = new RetryQueue(Path.Combine(StateDirectory, "retry-queue.json"), unreadable);
        Holds = new DeleteHoldStore(Path.Combine(StateDirectory, "delete-holds.json"), unreadable);
        LastSent = new LastSentStore(Path.Combine(StateDirectory, "last-sent.json"), unreadable);
        ForgetMovedTargets(servers.Value, unreadable);
    }

    private void ForgetMovedTargets(IReadOnlyList<ServerConfig> configured, Action<string> onUnreadable)
    {
        try
        {
            // Disabled targets too: one can come back enabled at another address.
            var moved = LastSent.ForgetMovedTargets(
                Path.Combine(StateDirectory, "target-addresses.json"), configured, onUnreadable);
            if (moved.Count > 0)
                _logger.LogWarning("Target(s) now at another host, port or base path; what they hold is unknown until files are sent again: {Targets}",
                    string.Join(", ", moved));
        }
        catch (Exception ex)
        {
            // Bookkeeping only: no fault here is worth not distributing.
            _logger.LogError(ex, "Could not check or save the target addresses; they are compared again at the next start");
        }
    }

    public string StateDirectory { get; }
    public PushLedger Ledger { get; }
    public RetryQueue Retries { get; }
    public DeleteHoldStore Holds { get; }
    public LastSentStore LastSent { get; }
    public IReadOnlyList<ServerConfig> Servers => _servers;

    /// <summary>
    /// Records each watched file's size and mtime before the watcher starts. A path no target has
    /// confirmed yet is judged against this: a chmod or chown moves neither. Nothing is sent from it.
    /// </summary>
    public int CaptureBaseline()
    {
        _baseline.Clear();
        try
        {
            foreach (var path in VerifyCommand.LocalFiles(_settings, null))
            {
                var info = new FileInfo(Path.Combine(_settings.WatchDirectory, path));
                _baseline[path] = (info.Length, info.LastWriteTimeUtc);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Could not read the watch tree for the attribute-change baseline; "
                + "a chmod or chown of a file not yet sent will send it");
        }
        return _baseline.Count;
    }

    /// <summary>
    /// Whether this held delete may be sent once due: only after its warning reached Discord, or when
    /// holds are off, or when no target would be sent it.
    /// </summary>
    internal bool MayApply(DeleteHoldStore.Hold hold) =>
        hold.AnnouncedAtUtc != null || _settings.DeleteHoldMinutes <= 0 || !AnyTargetReceives(hold.Path);

    /// <summary>Holds waiting for a warning that no post under way covers. A file that is back needs none.</summary>
    internal IReadOnlyList<DeleteHoldStore.Hold> AwaitingWarning() =>
        Holds.Unannounced()
            .Where(h => !MayApply(h) && !_announcing.ContainsKey(h.Path)
                && !File.Exists(Path.Combine(_settings.WatchDirectory, h.Path)))
            .ToList();

    /// <summary>
    /// Posts a warning and, only if Discord accepted it, starts the hold of each delete it named.
    /// </summary>
    internal async Task<bool> WarnAsync(IReadOnlyList<DeleteHoldStore.Hold> holds, Func<Task<bool>> post)
    {
        foreach (var h in holds)
            _announcing.TryAdd(h.Path, 0);
        try
        {
            var accepted = false;
            try
            {
                accepted = await post();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not announce the held deletes");
            }

            var reaching = holds.Where(h => h.AnnouncedAtUtc == null && AnyTargetReceives(h.Path)).ToList();
            if (reaching.Count == 0)
                return accepted;
            if (!accepted)
            {
                _logger.LogError("Held delete(s) NOT applied until their warning reaches Discord; it is posted again every 30 s: {Paths}",
                    string.Join(", ", reaching.Select(h => h.Path)));
                return false;
            }

            try
            {
                Holds.MarkAnnounced(reaching, DateTime.UtcNow, TimeSpan.FromMinutes(_settings.DeleteHoldMinutes));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Marked in memory only: a restart before it is due warns again and restarts the hold.
                _logger.LogError(ex, "Could not save the delete holds after announcing them");
            }
            return true;
        }
        finally
        {
            foreach (var h in holds)
                _announcing.TryRemove(h.Path, out _);
        }
    }

    public bool AnyTargetReceives(string relativePath) => _servers.Any(s => s.Accepts(relativePath));

    private static string BaselineKey(string relativePath) => relativePath.Replace('\\', '/');

    /// <summary>
    /// True when this target already holds the bytes of a Changed event, so sending them again
    /// would only replay an attribute change.
    /// </summary>
    internal bool AlreadyOn(ServerConfig server, FileChangeEvent file)
    {
        if (file.Operation != FileOperation.Upload || file.ChangeType != WatcherChangeTypes.Changed)
            return false;
        if (LastSent.Knows(file.RelativePath))
            return LastSent.Holds(file.RelativePath, server.Name, file.Md5);
        return _baseline.TryGetValue(BaselineKey(file.RelativePath), out var seen)
            && seen.Size == file.FileSize
            && file.LastWriteUtc == seen.LastWriteUtc;
    }

    internal string SnapshotRoot
    {
        get
        {
            var fallback = Path.Combine(Path.GetTempPath(), "ktp-file-distributor-snapshots");
            if (string.IsNullOrWhiteSpace(_settings.SnapshotDirectory))
                return fallback;
            if (BatchSnapshot.IsUnder(_settings.SnapshotDirectory, _settings.WatchDirectory))
            {
                _logger.LogError("SnapshotDirectory {Dir} is inside the watch tree; using {Fallback}",
                    _settings.SnapshotDirectory, fallback);
                return fallback;
            }
            return _settings.SnapshotDirectory;
        }
    }

    /// <summary>
    /// Distribute a batch of files to all enabled servers
    /// </summary>
    public async Task<DistributionResult> DistributeAsync(
        IReadOnlyList<FileChangeEvent> files,
        CancellationToken cancellationToken = default,
        DistributeOptions? options = null)
    {
        options ??= DistributeOptions.Change;
        // One batch at a time: overlapping batches let an older batch's replayed delete
        // land after a newer upload of the same path.
        await _batchGate.WaitAsync(cancellationToken);
        var announcement = Task.CompletedTask;
        try
        {
            var result = new DistributionResult { StartedAt = DateTime.UtcNow, Kind = options.Kind };

            using var snapshot = BatchSnapshot.Create(files, SnapshotRoot, _logger);
            result.Deferred = snapshot.Deferred;
            result.SnapshotFailures = snapshot.Failures;
            result.Files = ApplyDeleteHolds(snapshot.Files, options, result);

            var include = options.Include;
            if (options.SkipUnchanged)
            {
                // A file that cancelled a held delete must go out even if the bytes match.
                var cancelled = result.CancelledHolds.ToHashSet();
                include = (server, f) => (options.Include?.Invoke(server, f) ?? true)
                    && (cancelled.Contains(f.RelativePath) || !AlreadyOn(server, f));
            }

            // Awaited only once the gate is free, so an unreachable relay delays neither this batch nor the next.
            announcement = AnnounceAsync(options, result);
            try
            {
                return await SendAsync(result, options, include, cancellationToken);
            }
            finally
            {
                RecordOutcome(result, options.Include);
            }
        }
        finally
        {
            _batchGate.Release();
            await announcement;
        }
    }

    private async Task AnnounceAsync(DistributeOptions options, DistributionResult result)
    {
        if (options.AnnounceHolds == null || (result.HeldDeletes.Count == 0 && result.CancelledHolds.Count == 0))
            return;
        var held = result.HeldDeletes.Select(h => Holds.Get(h.Path)).OfType<DeleteHoldStore.Hold>().ToList();
        await WarnAsync(held, () => options.AnnounceHolds(result));
    }

    private List<FileChangeEvent> ApplyDeleteHolds(
        List<FileChangeEvent> files, DistributeOptions options, DistributionResult result)
    {
        var now = DateTime.UtcNow;
        var hold = TimeSpan.FromMinutes(_settings.DeleteHoldMinutes);
        var send = new List<FileChangeEvent>();

        foreach (var file in files)
        {
            if (file.Operation == FileOperation.Upload)
            {
                bool cancelled;
                try
                {
                    cancelled = Holds.Cancel(file.RelativePath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Cancel saves only after removing the hold. A restart restores it from disk,
                    // and a due hold whose file exists is not applied.
                    cancelled = true;
                    _logger.LogError(ex, "Could not save the delete holds after cancelling the hold on {File}",
                        file.RelativePath);
                }
                if (cancelled)
                {
                    _logger.LogWarning("Held delete of {File} cancelled: the file came back", file.RelativePath);
                    result.CancelledHolds.Add(file.RelativePath);
                }
                send.Add(file);
            }
            else if (options.HoldDeletes && _settings.DeleteHoldMinutes > 0)
            {
                DeleteHoldStore.Hold held;
                try
                {
                    held = Holds.Add(file.RelativePath, now, hold);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Add records the hold before saving it, so it is still held, in memory only:
                    // a restart before it is due forgets it and the file stays on every host.
                    held = Holds.Get(file.RelativePath)!;
                    _logger.LogError(ex, "Could not save the delete holds; the delete of {File} is held in memory only",
                        file.RelativePath);
                }
                if (AnyTargetReceives(file.RelativePath))
                    _logger.LogWarning("Delete of {File} held until {Due:u} or later, counted from its Discord warning; restore the file to cancel it",
                        file.RelativePath, held.DueUtc);
                else
                {
                    _logger.LogInformation("Delete of {File} held until {Due:u}; no target receives this path, so it deletes nothing",
                        file.RelativePath, held.DueUtc);
                    result.NoTargetHolds.Add(held.Path);
                }
                // The clock of one nobody was warned about has not started, however long ago it was held.
                result.HeldDeletes.Add((held.Path, held.AnnouncedAtUtc == null ? now + hold : held.DueUtc));
            }
            else
            {
                send.Add(file);
            }
        }

        return send;
    }

    /// <summary>
    /// Each target that would have taken a file the snapshot could not read. A file that is gone
    /// is not one: no delete was seen, so nothing should be sent for it.
    /// </summary>
    private List<(string Server, string Path)> UnsentPairs(
        DistributionResult result, Func<ServerConfig, FileChangeEvent, bool>? include) =>
        result.SnapshotFailures
            .Select(f => f.File)
            .Where(f => File.Exists(f.FullPath))
            .SelectMany(f => _servers
                .Where(s => s.Accepts(f.RelativePath) && (include?.Invoke(s, f) ?? true))
                .Select(s => (s.Name, f.RelativePath)))
            .ToList();

    private void RecordOutcome(DistributionResult result, Func<ServerConfig, FileChangeEvent, bool>? include)
    {
        if (result.CompletedAt == default)
            result.CompletedAt = DateTime.UtcNow;

        var happened = result.Files.Count > 0 || result.HeldDeletes.Count > 0 || result.CancelledHolds.Count > 0
            || result.SnapshotFailures.Count > 0 || result.Unchanged.Count > 0;
        if (!happened)
            return;

        if (_settings.PushLedgerEnabled)
        {
            try
            {
                Ledger.Append(result);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogError(ex, "Could not append to the push ledger {File}", Ledger.FilePath);
            }
        }

        if (_settings.RetryIntervalMinutes > 0)
        {
            try
            {
                var transitions = Retries.Record(result, DateTime.UtcNow, UnsentPairs(result, include));
                result.RetryFirstFailures = transitions.FirstFailures;
                result.RetryRecovered = transitions.Recovered;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogError(ex, "Could not update the retry queue");
            }
        }

        foreach (var file in result.Files)
            _baseline.TryRemove(BaselineKey(file.RelativePath), out _);

        try
        {
            LastSent.Record(result);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Fails safe: a path it cannot record is sent again on its next Changed event.
            _logger.LogError(ex, "Could not update the last-sent record");
        }
    }

    private async Task<DistributionResult> SendAsync(
        DistributionResult result, DistributeOptions options,
        Func<ServerConfig, FileChangeEvent, bool>? include, CancellationToken cancellationToken)
    {
        var perServer = _servers.ToDictionary(
            s => s,
            s => FilesForServer(s, result.Files)
                .Where(f => include?.Invoke(s, f) ?? true)
                .ToList());

        // What the embed and ledger report is what some server was actually given.
        var given = perServer.Values.SelectMany(l => l).Select(f => f.RelativePath).ToHashSet();
        if (options.SkipUnchanged)
        {
            var unchanged = result.Files
                .Where(f => !given.Contains(f.RelativePath) && _servers.Any(s => s.Accepts(f.RelativePath)))
                .ToList();
            if (unchanged.Count > 0)
            {
                result.Unchanged = unchanged.Select(f => f.RelativePath).ToList();
                result.Files = result.Files.Except(unchanged).ToList();
                _logger.LogInformation("Not sent, no byte change since the last send or since the service started (--resend sends anyway): {Paths}",
                    string.Join(", ", result.Unchanged));
            }
        }
        if (options.Include != null)
            result.Files = result.Files.Where(f => given.Contains(f.RelativePath)).ToList();

        if (result.Files.Count == 0)
        {
            result.CompletedAt = DateTime.UtcNow;
            return result;
        }

        if (_servers.Count == 0)
        {
            _logger.LogWarning("No enabled servers configured for distribution");
            result.CompletedAt = DateTime.UtcNow;
            return result;
        }

        _logger.LogInformation(
            "Starting {Kind} distribution of {FileCount} file(s) ({Deletes} delete(s)) to {ServerCount} server(s)",
            result.Kind, result.Files.Count, result.DeleteCount, _servers.Count);

        // A retry or hold release names its targets; the rest are not part of it at all.
        // SSH.NET's calls block; started inline, each target would finish before the next began.
        var uploadTasks = _servers
            .Where(server => options.Include == null || perServer[server].Count > 0)
            .Select(server => Task.Run(() => UploadToServerAsync(server, perServer[server], cancellationToken)))
            .ToList();

        var serverResults = await Task.WhenAll(uploadTasks);
        result.ServerResults = serverResults.ToList();
        result.CompletedAt = DateTime.UtcNow;

        _logger.LogInformation(
            "Distribution complete: {Success}/{Total} servers, {Duration:F1}s",
            result.SuccessCount, result.TotalServers, result.TotalDuration.TotalSeconds);

        return result;
    }

    /// <summary>
    /// The part of a batch this server takes. Deletions are filtered too: a path a
    /// server never receives must not be deleted there either.
    /// </summary>
    public static IReadOnlyList<FileChangeEvent> FilesForServer(
        ServerConfig server, IReadOnlyList<FileChangeEvent> files) =>
        files.Where(f => server.Accepts(f.RelativePath)).ToList();

    private async Task<ServerUploadResult> UploadToServerAsync(
        ServerConfig server,
        IReadOnlyList<FileChangeEvent> batch,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = new ServerUploadResult { ServerName = server.Name };

        var files = batch;
        result.Files = files.Select(f => f.RelativePath).ToList();
        if (files.Count == 0)
        {
            // Nothing to deliver, so don't connect: an unreachable host has nothing to fail.
            // Skipped, not a real success -- a Discord embed distinguishes this from an
            // actual 0.0s upload, which used to be indistinguishable.
            result.Success = true;
            result.Skipped = true;
            _logger.LogDebug("No file in this batch applies to {Server}; skipped", server.Name);
            return result;
        }

        string? rejectedHostKey = null;
        try
        {
            SftpClient client;
            try
            {
                client = _clients.Create(server, fp => rejectedHostKey = fp);
            }
            catch (Exception ex)
            {
                // A missing/malformed privateKeyPath throws here while building the
                // PrivateKeyFile — before the retry loop's try/catch. Keep it a
                // per-server failure; unguarded it faulted Task.WhenAll and
                // discarded the whole batch's ServerResults, including servers
                // that had already finished successfully.
                result.ErrorMessage = ex.Message;
                _logger.LogError(ex, "Failed to create SFTP client for {Server}", server.Name);
                return result;
            }

            using (client)
            {
            for (int attempt = 1; attempt <= _settings.UploadRetryCount; attempt++)
            {
                try
                {
                    // Connect before taking an upload slot, so an unreachable host spends its
                    // timeouts without holding a slot the healthy hosts are waiting for.
                    await ConnectAsync(client, cancellationToken);
                    _logger.LogDebug("Connected to {Server}", server.Name);

                    var failed = new List<string>();

                    await _semaphore.WaitAsync(cancellationToken);
                    try
                    {
                        foreach (var file in files)
                        {
                            cancellationToken.ThrowIfCancellationRequested();

                            try
                            {
                                if (file.Operation == FileOperation.Delete)
                                {
                                    await DeleteFileAsync(client, server, file);
                                }
                                else
                                {
                                    await UploadFileAsync(client, server, file);
                                }
                            }
                            catch (Exception ex) when (client.IsConnected)
                            {
                                // Record and keep going. A file that can never be applied
                                // -- wrong owner, permission-denied stat -- would otherwise
                                // block every file ordered after it on this host, on every
                                // retry and every later batch containing it.
                                //
                                // The IsConnected filter is about LATENCY, not correctness:
                                // the batch replays either way (failed.Count > 0 reaches the
                                // same disconnect/delay/continue the outer catch uses). What
                                // it buys is not grinding the remaining files against a
                                // half-open socket at ConnectionTimeoutSeconds each, while
                                // holding a MaxConcurrentUploads slot. IsConnected lags
                                // a real drop, so it misfiles some connection faults as
                                // per-file ones -- harmless, because those files fail too and
                                // route to the same replay.
                                failed.Add(file.RelativePath);
                                _logger.LogError(ex, "Failed to apply {File} to {Server}",
                                    file.RelativePath, server.Name);
                            }
                        }
                    }
                    finally
                    {
                        _semaphore.Release();
                    }

                    if (failed.Count == 0)
                    {
                        result.Success = true;
                        _logger.LogDebug(
                            "Uploaded {Count} file(s) to {Server} in {Duration}ms",
                            files.Count, server.Name, stopwatch.ElapsedMilliseconds);
                        break;
                    }

                    if (attempt < _settings.UploadRetryCount)
                    {
                        _logger.LogWarning(
                            "{Count} file(s) failed on {Server}, attempt {Attempt}/{Max}; replaying batch",
                            failed.Count, server.Name, attempt, _settings.UploadRetryCount);

                        if (client.IsConnected)
                            client.Disconnect();

                        await Task.Delay(_settings.RetryDelayMs, cancellationToken);
                        continue;
                    }

                    result.FailedFiles = failed;
                    // Named, not just counted: a per-server count tells the operator
                    // something broke but not what is now stale on that host.
                    result.ErrorMessage = failed.Count <= 5
                        ? $"{failed.Count} file(s) failed: {string.Join(", ", failed)}"
                        : $"{failed.Count} file(s) failed: {string.Join(", ", failed.GetRange(0, 5))}, ...";
                    _logger.LogError(
                        "Failed to apply {Count} file(s) to {Server} after {Attempts} attempts: {Files}",
                        failed.Count, server.Name, _settings.UploadRetryCount, string.Join(", ", failed));
                    break;
                }
                // Shutdown is not an upload failure. Without this the token raised at
                // the top of the file loop is logged as "attempt N failed, retrying"
                // and, on the final attempt, swallowed into a normal failed result.
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                // A wrong host key does not get better on retry.
                catch (Exception ex) when (rejectedHostKey != null)
                {
                    result.ErrorMessage = HostKeyPolicy.Refusal(server.HostKeySha256, rejectedHostKey);
                    _logger.LogError(ex, "Skipped {Server}, nothing sent to it: {Reason}", server.Name, result.ErrorMessage);
                    break;
                }
                catch (Exception ex) when (attempt < _settings.UploadRetryCount)
                {
                    _logger.LogWarning(
                        ex, "Attempt {Attempt}/{Max} failed for {Server}, retrying...",
                        attempt, _settings.UploadRetryCount, server.Name);

                    if (client.IsConnected)
                        client.Disconnect();

                    await Task.Delay(_settings.RetryDelayMs, cancellationToken);
                }
                catch (Exception ex)
                {
                    result.ErrorMessage = ex.Message;
                    _logger.LogError(
                        ex, "Failed to upload to {Server} after {Attempts} attempts",
                        server.Name, _settings.UploadRetryCount);
                }
                finally
                {
                    if (client.IsConnected)
                        client.Disconnect();
                }
            }
            }
        }
        finally
        {
            stopwatch.Stop();
            result.Duration = stopwatch.Elapsed;
            if (!result.Success && result.FailedFiles.Count == 0)
                result.FailedFiles = result.Files.ToList();
        }

        return result;
    }

    // A dedicated thread per connect: a dead host blocks for the whole timeout, and on pool
    // threads a fleet's worth of those would wait on each other for a thread to run on.
    private static Task ConnectAsync(SftpClient client, CancellationToken cancellationToken) =>
        Task.Factory.StartNew(client.Connect, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private async Task UploadFileAsync(SftpClient client, ServerConfig server, FileChangeEvent file)
    {
        var remotePath = BuildRemotePath(server.RemoteBasePath, file.RelativePath);
        var remoteDir = Path.GetDirectoryName(remotePath)?.Replace('\\', '/') ?? "/";

        // Ensure directory exists
        EnsureRemoteDirectoryExists(client, remoteDir);

        // Write a temp file beside the target and rename it over, so a reader never sees a
        // partial file and a transfer that dies leaves the old copy intact, not a truncated one.
        var tempPath = remotePath + TempSuffix;
        try
        {
            await using (var fileStream = File.OpenRead(file.SnapshotPath ?? file.FullPath))
            {
                client.UploadFile(fileStream, tempPath, true);
            }

            CopyModeIfPresent(client, remotePath, tempPath);
            client.RenameFile(tempPath, remotePath, isPosix: true);
        }
        catch
        {
            TryDeleteTemp(client, tempPath);
            throw;
        }

        _logger.LogDebug("Uploaded {File} to {Server}:{Path}", file.RelativePath, server.Name, remotePath);
    }

    internal const string TempSuffix = ".ktpdist-tmp";

    // An in-place overwrite kept the target's mode; a renamed-in file would otherwise take the
    // SFTP server's default.
    private void CopyModeIfPresent(SftpClient client, string remotePath, string tempPath)
    {
        try
        {
            if (!client.Exists(remotePath))
                return;
            client.ChangePermissions(tempPath, ModeOf(client.GetAttributes(remotePath)));
        }
        catch (Exception ex) when (client.IsConnected && ex is not Renci.SshNet.Common.SshConnectionException)
        {
            _logger.LogWarning(ex, "Could not copy the mode of {Path}; the new file keeps the server default", remotePath);
        }
    }

    internal static short ModeOf(Renci.SshNet.Sftp.SftpFileAttributes a)
    {
        int Digit(bool r, bool w, bool x) => (r ? 4 : 0) + (w ? 2 : 0) + (x ? 1 : 0);
        var special = Digit(a.IsUIDBitSet, a.IsGroupIDBitSet, a.IsStickyBitSet);
        var octal = special * 1000
            + Digit(a.OwnerCanRead, a.OwnerCanWrite, a.OwnerCanExecute) * 100
            + Digit(a.GroupCanRead, a.GroupCanWrite, a.GroupCanExecute) * 10
            + Digit(a.OthersCanRead, a.OthersCanWrite, a.OthersCanExecute);
        return (short)octal;
    }

    private void TryDeleteTemp(SftpClient client, string tempPath)
    {
        try
        {
            if (client.IsConnected && client.Exists(tempPath))
                client.DeleteFile(tempPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not remove temp file {Path}", tempPath);
        }
    }

    private Task DeleteFileAsync(SftpClient client, ServerConfig server, FileChangeEvent file)
    {
        var remotePath = BuildRemotePath(server.RemoteBasePath, file.RelativePath);

        // Failures propagate into the retry loop like uploads do -- swallowing
        // them reported Success=true for a server still holding the stale file.
        if (client.Exists(remotePath))
        {
            client.DeleteFile(remotePath);
            _logger.LogDebug("Deleted {File} from {Server}", file.RelativePath, server.Name);
        }

        return Task.CompletedTask;
    }

    internal static string BuildRemotePath(string basePath, string relativePath)
    {
        // Normalize to forward slashes for Linux
        var normalized = relativePath.Replace('\\', '/');

        // Prevent path traversal — reject relative paths that escape the base directory
        if (normalized.Contains("../") || normalized.Contains("/..") || normalized == "..")
            throw new ArgumentException($"Relative path contains traversal: {relativePath}");

        return $"{basePath.TrimEnd('/')}/{normalized.TrimStart('/')}";
    }

    private void EnsureRemoteDirectoryExists(SftpClient client, string remotePath)
    {
        var parts = remotePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var currentPath = "";

        foreach (var part in parts)
        {
            currentPath = $"{currentPath}/{part}";
            try
            {
                if (!client.Exists(currentPath))
                {
                    client.CreateDirectory(currentPath);
                    _logger.LogDebug("Created remote directory: {Path}", currentPath);
                }
            }
            catch (Renci.SshNet.Common.SshException)
            {
                // Directory may already exist or permission issue — continue to next segment
            }
            catch (IOException)
            {
                // Network I/O issue — continue, upload will fail with a clearer error
            }
        }
    }
}
