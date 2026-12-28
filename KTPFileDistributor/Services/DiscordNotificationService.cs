using System.Net.Http.Json;
using System.Text.Json;
using KTPFileDistributor.Config;
using KTPFileDistributor.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KTPFileDistributor.Services;

/// <summary>
/// Sends notifications to Discord via the KTP Discord Relay
/// </summary>
public class DiscordNotificationService
{
    private readonly ILogger<DiscordNotificationService> _logger;
    private readonly DiscordSettings _settings;
    private readonly HttpClient _httpClient;

    public DiscordNotificationService(
        ILogger<DiscordNotificationService> logger,
        IOptions<DiscordSettings> settings,
        HttpClient httpClient)
    {
        _logger = logger;
        _settings = settings.Value;
        _httpClient = httpClient;
    }

    internal bool CanSend => _settings.Enabled && !string.IsNullOrEmpty(_settings.RelayUrl) && _settings.GetAllChannelIds().Any();

    /// <summary>
    /// Send a distribution result notification to Discord
    /// </summary>
    public async Task NotifyDistributionResultAsync(DistributionResult result, CancellationToken cancellationToken = default)
    {
        if (!_settings.Enabled)
            return;

        var clean = result.AllSuccessful && result.SnapshotFailures.Count == 0;
        if (clean && !_settings.NotifyOnSuccess)
            return;

        if (!clean && !_settings.NotifyOnFailure)
            return;

        try
        {
            var embed = BuildResultEmbed(result);
            await SendMessageAsync(null, new[] { embed }, cancellationToken);
            _logger.LogDebug("Discord notification sent");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send Discord notification");
        }
    }

    /// <summary>
    /// Send a startup notification
    /// </summary>
    public async Task NotifyStartupAsync(string watchDirectory, int serverCount, CancellationToken cancellationToken = default)
    {
        if (!_settings.Enabled)
            return;

        try
        {
            var embed = new
            {
                title = "KTP File Distributor Started",
                color = 3447003, // Blue
                fields = new[]
                {
                    new { name = "Watch Directory", value = $"`{watchDirectory}`", inline = true },
                    new { name = "Target Servers", value = serverCount.ToString(), inline = true }
                },
                timestamp = DateTime.UtcNow.ToString("O")
            };

            await SendMessageAsync(null, new[] { embed }, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send startup notification");
        }
    }

    /// <summary>
    /// Send a shutdown notification
    /// </summary>
    public async Task NotifyShutdownAsync(
        IReadOnlyList<string>? unsentPaths = null, CancellationToken cancellationToken = default)
    {
        if (!_settings.Enabled)
            return;

        try
        {
            await SendMessageAsync(null, new[] { BuildShutdownEmbed(unsentPaths) }, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send shutdown notification");
        }
    }

    internal static object BuildShutdownEmbed(IReadOnlyList<string>? unsentPaths)
    {
        if (unsentPaths is not { Count: > 0 })
        {
            return new
            {
                title = "KTP File Distributor Shutting Down",
                color = 15105570, // Orange
                timestamp = DateTime.UtcNow.ToString("O")
            };
        }

        return new
        {
            title = "KTP File Distributor Shutting Down",
            color = 15105570, // Orange
            fields = new object[]
            {
                new
                {
                    name = $"NOT sent ({unsentPaths.Count} change(s) still debouncing; send them with --resend)",
                    value = ListWithOverflow(unsentPaths.Select(p => $"- `{p}`"), "file"),
                    inline = false
                }
            },
            timestamp = DateTime.UtcNow.ToString("O")
        };
    }

    /// <summary>
    /// Watcher errors drop events and nothing rescans the tree, so this has to reach a person.
    /// </summary>
    public async Task NotifyWatcherErrorAsync(string message, DateTime atUtc, CancellationToken cancellationToken = default)
    {
        if (!_settings.Enabled)
            return;

        try
        {
            var embed = new
            {
                title = "File Distributor: watcher error, changes may have been missed",
                color = 15548997, // Red
                description =
                    $"The file watcher reported an error. Changes made around {atUtc:yyyy-MM-dd HH:mm:ss} UTC "
                    + "may never have been seen, so those files were not distributed. Send any file copied in "
                    + "around then with --resend <path>.",
                fields = new[] { new { name = "Error", value = Summarize(message), inline = false } },
                timestamp = DateTime.UtcNow.ToString("O")
            };

            await SendMessageAsync(null, new[] { embed }, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send watcher error notification");
        }
    }

    // Cuts at a line boundary and says how many lines it dropped; a bare "..." reads as a short list.
    internal static string ListWithOverflow(IEnumerable<string> lines, string noun, int limit = 1000)
    {
        var all = lines.ToList();
        var text = string.Join("\n", all);
        if (text.Length <= limit)
            return text;

        var cut = text[..(limit - 40)].LastIndexOf('\n');
        if (cut < 0) cut = limit - 40;
        var shown = text[..cut].Count(c => c == '\n') + 1;
        return text[..cut] + $"\n... (+{all.Count - shown} more {noun}(s))";
    }

    // Full detail stays in journalctl; the embed only needs enough to tell
    // servers apart. Paths are the long part -- 25 targets of full relative
    // paths blows the 1024-char field on the one failure that hits every host.
    private static string Summarize(string? message)
    {
        if (string.IsNullOrEmpty(message)) return "unknown error";
        // Flatten first: the truncation below counts newlines to report how many
        // servers it dropped, so an embedded newline makes that count negative.
        message = message.ReplaceLineEndings(" ");
        return message.Length <= 90 ? message : message[..87] + "...";
    }

    internal object BuildResultEmbed(DistributionResult result)
    {
        var clean = result.AllSuccessful && result.SnapshotFailures.Count == 0;
        var status = clean ? "SUCCESS" : "PARTIAL FAILURE";
        var deletes = result.DeleteCount;

        // A delete removes the file from every host, so it must not read like an upload.
        var kind = result.Kind == "change" ? "" : $" ({result.Kind})";
        var title = deletes > 0
            ? $"File Distribution{kind}: {status} - {deletes} file(s) DELETED fleet-wide"
            : $"File Distribution{kind}: {status}";
        var color = !clean ? 15548997 // Red
            : deletes > 0 ? 10181046  // Purple
            : 5763719;                // Green

        var fileList = ListWithOverflow(result.Files.Select(f =>
            f.Operation == FileOperation.Delete
                ? $"- DELETED `{f.RelativePath}`"
                : $"- UPLOADED `{f.RelativePath}` ({FormatBytes(f.FileSize)}{ShortMd5(f.Md5)})"), "file");
        if (fileList.Length == 0)
            fileList = "(none)";

        var serverStatus = string.Join("\n", result.ServerResults.Select(s =>
            s.Skipped
                ? $"- {s.ServerName} skipped (filtered)"
                : s.Success
                    ? $"- {s.ServerName} ({s.Duration.TotalSeconds:F1}s)"
                    : $"- {s.ServerName} FAILED: {Summarize(s.ErrorMessage)}"));

        // Truncation has to say what it dropped. One bad file mode fails identically
        // on all 25 targets, which is exactly when the operator needs to see how wide
        // it went -- a bare "..." reads as a short list.
        if (serverStatus.Length > 1000)
        {
            var cut = serverStatus[..960].LastIndexOf('\n');
            if (cut < 0) cut = 960;
            var shown = serverStatus[..cut].Count(c => c == '\n') + 1;
            serverStatus = serverStatus[..cut]
                + $"\n... (+{result.ServerResults.Count - shown} more server(s))";
        }

        var fields = new List<object>
        {
            new { name = "Files", value = fileList, inline = false },
            new
            {
                name = "Servers",
                value = result.SkippedCount > 0
                    ? $"{result.SuccessCount}/{result.TotalServers} successful ({result.SkippedCount} skipped)"
                    : $"{result.SuccessCount}/{result.TotalServers} successful",
                inline = true
            },
            new { name = "Duration", value = $"{result.TotalDuration.TotalSeconds:F1}s", inline = true },
            new { name = "Data Transferred", value = FormatBytes(result.TotalBytesTransferred), inline = true },
            new { name = "Server Details", value = serverStatus.Length == 0 ? "(none contacted)" : serverStatus, inline = false }
        };

        var notSent = result.SnapshotFailures.Select(f => $"- `{f.File.RelativePath}`: {Summarize(f.Error)}")
            .Concat(result.Deferred.Select(f => $"- `{f.RelativePath}` (still changing; deferred)"))
            .ToList();
        if (notSent.Count > 0)
            fields.Add(new { name = "Not sent", value = ListWithOverflow(notSent, "file"), inline = false });

        return new
        {
            title,
            color,
            fields = fields.ToArray(),
            timestamp = DateTime.UtcNow.ToString("O")
        };
    }

    // Enough to match an embed line to the push ledger and to `md5sum` on a host.
    internal static string ShortMd5(string? md5) =>
        string.IsNullOrEmpty(md5) ? "" : $", md5 {md5[..Math.Min(8, md5.Length)]}";

    /// <param name="noTarget">
    /// Paths no enabled target receives: held ones (also in <paramref name="held"/>) at hold time,
    /// released ones at release. Neither deletes anything.
    /// </param>
    internal static object BuildDeleteHoldEmbed(
        IReadOnlyList<(string Path, DateTime DueUtc)> held, IReadOnlyList<string> cancelled,
        IReadOnlyList<string>? noTarget = null)
    {
        noTarget ??= Array.Empty<string>();
        var nowhere = noTarget.ToHashSet(StringComparer.Ordinal);
        var reaching = held.Where(h => !nowhere.Contains(h.Path)).ToList();

        var fields = new List<object>();
        if (reaching.Count > 0)
            fields.Add(new
            {
                name = $"HELD: {reaching.Count} delete(s) will apply to every server",
                value = ListWithOverflow(reaching.Select(h => $"- `{h.Path}` at {h.DueUtc:HH:mm} UTC"), "file"),
                inline = false
            });
        if (noTarget.Count > 0)
            fields.Add(new
            {
                name = $"No target receives this path: {noTarget.Count}, nothing is deleted",
                value = ListWithOverflow(noTarget.Select(p => $"- `{p}`"), "file"),
                inline = false
            });
        if (cancelled.Count > 0)
            fields.Add(new
            {
                name = $"Cancelled: {cancelled.Count} held delete(s), the file came back",
                value = ListWithOverflow(cancelled.Select(p => $"- `{p}`"), "file"),
                inline = false
            });

        return new
        {
            title = reaching.Count > 0 ? "File Distributor: fleet-wide DELETE pending"
                : cancelled.Count > 0 ? "File Distributor: held delete cancelled"
                : "File Distributor: delete reaches no target",
            description = reaching.Count > 0
                ? "These files left the watch tree (a delete or a rename). Put the file back at the same path "
                  + "before the time shown to cancel; otherwise it is deleted from every server that receives it."
                : noTarget.Count > 0 && cancelled.Count == 0
                    ? "Every enabled target filters these paths out, so no server is sent a delete for them."
                    : null,
            color = reaching.Count > 0 ? 15105570 : 3447003, // Orange or Blue
            fields = fields.ToArray(),
            timestamp = DateTime.UtcNow.ToString("O")
        };
    }

    /// <returns>
    /// True when Discord accepted the message on at least one channel. False when it is off, not
    /// configured or unreachable: nobody was told, so the caller must not apply the delete.
    /// </returns>
    public async Task<bool> NotifyDeleteHoldAsync(
        IReadOnlyList<(string Path, DateTime DueUtc)> held, IReadOnlyList<string> cancelled,
        CancellationToken cancellationToken = default, IReadOnlyList<string>? noTarget = null)
    {
        noTarget ??= Array.Empty<string>();
        if (!_settings.Enabled || (held.Count == 0 && cancelled.Count == 0 && noTarget.Count == 0))
            return false;

        try
        {
            return await SendMessageAsync(null, new[] { BuildDeleteHoldEmbed(held, cancelled, noTarget) }, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send delete-hold notification");
            return false;
        }
    }

    /// <summary>
    /// A retry pass speaks only when a pair changes state: its first failure, its landing, or its
    /// being dropped. A pair that fails again on every pass stays quiet.
    /// </summary>
    internal static List<object> BuildRetryStateEmbeds(
        IReadOnlyList<RetryPair> firstFailures, IReadOnlyList<RetryPair> recovered,
        IReadOnlyList<RetryPair> dropped, int retryMinutes)
    {
        static string Line(RetryPair p) =>
            $"- {p.Server}: {(p.Operation == FileOperation.Delete ? "DELETE" : "UPLOAD")} `{p.Path}`";

        // A queue written by an older version can lack the first-failure time.
        static string LineWithHistory(RetryPair p) => Line(p) + (p.Failures == 0 ? ""
            : p.FirstFailedUtc == default ? $" (failed {p.Failures}x)"
            : $" (failed {p.Failures}x since {p.FirstFailedUtc:MM-dd HH:mm} UTC)");

        var embeds = new List<object>();
        if (firstFailures.Count > 0)
            embeds.Add(new
            {
                title = $"File Distributor: {firstFailures.Count} retry pair(s) not landing",
                description = $"Still retried every {retryMinutes} min, without another message. "
                    + "You get one more when each lands or is dropped.",
                color = 15548997, // Red
                fields = new object[]
                {
                    new { name = "Pairs", value = ListWithOverflow(firstFailures.Select(Line), "pair"), inline = false }
                },
                timestamp = DateTime.UtcNow.ToString("O")
            });

        if (recovered.Count > 0 || dropped.Count > 0)
        {
            var fields = new List<object>();
            if (recovered.Count > 0)
                fields.Add(new { name = $"Landed: {recovered.Count}", value = ListWithOverflow(recovered.Select(LineWithHistory), "pair"), inline = false });
            if (dropped.Count > 0)
                fields.Add(new
                {
                    name = $"No longer retried: {dropped.Count} (filtered out, overtaken, or target removed)",
                    value = ListWithOverflow(dropped.Select(LineWithHistory), "pair"),
                    inline = false
                });
            embeds.Add(new
            {
                title = recovered.Count > 0
                    ? $"File Distributor: {recovered.Count} retry pair(s) recovered"
                    : $"File Distributor: {dropped.Count} retry pair(s) dropped",
                color = recovered.Count > 0 ? 5763719 : 3447003, // Green or Blue
                fields = fields.ToArray(),
                timestamp = DateTime.UtcNow.ToString("O")
            });
        }
        return embeds;
    }

    public async Task NotifyRetryStateAsync(
        IReadOnlyList<RetryPair> firstFailures, IReadOnlyList<RetryPair> recovered,
        IReadOnlyList<RetryPair> dropped, int retryMinutes, CancellationToken cancellationToken = default)
    {
        if (!_settings.Enabled)
            return;

        var failures = _settings.NotifyOnFailure ? firstFailures : Array.Empty<RetryPair>();
        var good = _settings.NotifyOnSuccess ? recovered : Array.Empty<RetryPair>();
        var embeds = BuildRetryStateEmbeds(failures, good, dropped, retryMinutes);
        if (embeds.Count == 0)
            return;

        try
        {
            await SendMessageAsync(null, embeds.ToArray(), cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send retry state notification");
        }
    }

    // The relay passes Discord's own status through, so a success here is Discord's.
    private async Task<bool> SendMessageAsync(string? content, object[]? embeds, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(_settings.RelayUrl))
        {
            _logger.LogWarning("Discord relay URL not configured");
            return false;
        }

        var channelIds = _settings.GetAllChannelIds().ToList();
        if (channelIds.Count == 0)
        {
            _logger.LogWarning("No Discord channel IDs configured");
            return false;
        }

        var accepted = false;

        // Send to all configured channels
        foreach (var channelId in channelIds)
        {
            try
            {
                var payload = new
                {
                    channelId,
                    content = content ?? "",
                    embeds
                };

                using var request = new HttpRequestMessage(HttpMethod.Post, _settings.RelayUrl);
                request.Headers.Add("X-Relay-Auth", _settings.AuthSecret);
                request.Content = JsonContent.Create(payload);

                using var response = await _httpClient.SendAsync(request, cancellationToken);

                if (response.IsSuccessStatusCode)
                {
                    accepted = true;
                }
                else
                {
                    var body = await response.Content.ReadAsStringAsync(cancellationToken);
                    _logger.LogWarning("Discord relay returned {StatusCode} for channel {ChannelId}: {Body}",
                        response.StatusCode, channelId, body);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send to Discord channel {ChannelId}", channelId);
            }
        }
        return accepted;
    }

    private static string FormatBytes(long bytes)
    {
        string[] sizes = { "B", "KB", "MB", "GB" };
        int order = 0;
        double size = bytes;
        while (size >= 1024 && order < sizes.Length - 1)
        {
            order++;
            size /= 1024;
        }
        return $"{size:F1} {sizes[order]}";
    }
}
