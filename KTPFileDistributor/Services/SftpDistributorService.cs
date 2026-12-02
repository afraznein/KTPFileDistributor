using System.Collections.Concurrent;
using System.Diagnostics;
using KTPFileDistributor.Config;
using KTPFileDistributor.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Renci.SshNet;

namespace KTPFileDistributor.Services;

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
    private readonly ConcurrentDictionary<string, byte> _unpinnedLogged = new();

    public SftpDistributorService(
        ILogger<SftpDistributorService> logger,
        IOptions<AppSettings> settings,
        IOptions<List<ServerConfig>> servers)
    {
        _logger = logger;
        _settings = settings.Value;
        _servers = servers.Value.Where(s => s.Enabled).ToList();
        _semaphore = new SemaphoreSlim(_settings.MaxConcurrentUploads);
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
        CancellationToken cancellationToken = default)
    {
        // One batch at a time: overlapping batches let an older batch's replayed delete
        // land after a newer upload of the same path.
        await _batchGate.WaitAsync(cancellationToken);
        try
        {
            var result = new DistributionResult { StartedAt = DateTime.UtcNow };

            using var snapshot = BatchSnapshot.Create(files, SnapshotRoot, _logger);
            result.Files = snapshot.Files;
            result.Deferred = snapshot.Deferred;
            result.SnapshotFailures = snapshot.Failures;

            if (snapshot.Files.Count == 0)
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
                "Starting distribution of {FileCount} file(s) ({Deletes} delete(s)) to {ServerCount} server(s)",
                snapshot.Files.Count, result.DeleteCount, _servers.Count);

            var uploadTasks = _servers.Select(server =>
                UploadToServerAsync(server, snapshot.Files, cancellationToken));

            var serverResults = await Task.WhenAll(uploadTasks);
            result.ServerResults = serverResults.ToList();
            result.CompletedAt = DateTime.UtcNow;

            _logger.LogInformation(
                "Distribution complete: {Success}/{Total} servers, {Duration:F1}s",
                result.SuccessCount, result.TotalServers, result.TotalDuration.TotalSeconds);

            return result;
        }
        finally
        {
            _batchGate.Release();
        }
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

        var files = FilesForServer(server, batch);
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
                client = CreateSftpClient(server, fp => rejectedHostKey = fp);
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
                    client.Connect();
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
                    result.ErrorMessage = $"host key refused (offered SHA256:{rejectedHostKey})";
                    _logger.LogError(ex, "Refused {Server}: host key SHA256:{Offered} does not match its pin, or it has none and RequireHostKeys is on",
                        server.Name, rejectedHostKey);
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
        }

        return result;
    }

    private SftpClient CreateSftpClient(ServerConfig server, Action<string> onRejected)
    {
        ConnectionInfo connectionInfo;

        if (!string.IsNullOrEmpty(server.PrivateKeyPath))
        {
            // Key-based authentication
            var keyFile = string.IsNullOrEmpty(server.PrivateKeyPassphrase)
                ? new PrivateKeyFile(server.PrivateKeyPath)
                : new PrivateKeyFile(server.PrivateKeyPath, server.PrivateKeyPassphrase);

            connectionInfo = new ConnectionInfo(
                server.Host,
                server.Port,
                server.Username,
                new PrivateKeyAuthenticationMethod(server.Username, keyFile));
        }
        else
        {
            // Password authentication
            connectionInfo = new ConnectionInfo(
                server.Host,
                server.Port,
                server.Username,
                new PasswordAuthenticationMethod(server.Username, server.Password ?? ""));
        }

        connectionInfo.Timeout = TimeSpan.FromSeconds(_settings.ConnectionTimeoutSeconds);

        var client = new SftpClient(connectionInfo);
        client.HostKeyReceived += (_, e) =>
        {
            var offered = e.FingerPrintSHA256;
            switch (HostKeyPolicy.Decide(server.HostKeySha256, offered, _settings.RequireHostKeys))
            {
                case HostKeyDecision.Match:
                    e.CanTrust = true;
                    break;
                case HostKeyDecision.Unpinned:
                    e.CanTrust = true;
                    if (_unpinnedLogged.TryAdd(server.Name, 0))
                        _logger.LogWarning(
                            "{Server} has no hostKeySha256; accepting SHA256:{Offered}. Pin it in servers.json.",
                            server.Name, offered);
                    break;
                default:
                    e.CanTrust = false;
                    onRejected(offered);
                    break;
            }
        };
        return client;
    }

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

    private static string BuildRemotePath(string basePath, string relativePath)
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
