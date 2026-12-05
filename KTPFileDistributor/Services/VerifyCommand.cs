using System.Security.Cryptography;
using KTPFileDistributor.Config;
using KTPFileDistributor.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KTPFileDistributor.Services;

public enum DriftKind
{
    Ok,
    Missing,
    Size,
    Md5
}

/// <summary>
/// `--verify`: compares the md5 of every watched file in the tree with the copy on every
/// target that accepts it, and reports drift. It only reads, locally and remotely.
/// </summary>
public static class VerifyCommand
{
    public sealed record Options(string? Prefix, string? Server, bool All = false);

    public static Options? Parse(string[] args)
    {
        var i = Array.IndexOf(args, "--verify");
        if (i < 0)
            return null;

        string? Value(string flag)
        {
            var at = Array.IndexOf(args, flag);
            return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
        }

        return new Options(Value("--prefix"), Value("--server"), args.Contains("--all"));
    }

    /// <summary>The watched files under the tree, as watch-relative paths with `/` separators.</summary>
    public static List<string> LocalFiles(AppSettings settings, string? prefix)
    {
        var option = settings.IncludeSubdirectories ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        return Directory.EnumerateFiles(settings.WatchDirectory, "*", option)
            .Select(p => Path.GetRelativePath(settings.WatchDirectory, p).Replace('\\', '/'))
            .Where(p => PatternMatcher.MatchesWatchPatterns(p, settings.WatchPatterns))
            .Where(p => string.IsNullOrEmpty(prefix) || p.StartsWith(prefix.TrimStart('/'), StringComparison.Ordinal))
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The md5 is fetched only when existence and size agree, since it costs a full download.</summary>
    public static DriftKind Classify(long localSize, string localMd5, bool remoteExists, long remoteSize, Func<string> remoteMd5)
    {
        if (!remoteExists) return DriftKind.Missing;
        if (remoteSize != localSize) return DriftKind.Size;
        return string.Equals(localMd5, remoteMd5(), StringComparison.OrdinalIgnoreCase) ? DriftKind.Ok : DriftKind.Md5;
    }

    /// <returns>0 no drift, 2 drift found, 1 a target could not be checked or nothing was checked.</returns>
    public static int Run(Options options, AppSettings settings, List<ServerConfig> servers, ILoggerFactory loggers, TextWriter output)
    {
        // Every md5 is a download, so an unscoped run reads every map off every instance,
        // matches in progress or not.
        if (options.Prefix == null && options.Server == null && !options.All)
        {
            output.WriteLine("Refused: an unscoped run downloads every watched file from every target. "
                + "Narrow it with --prefix or --server, or pass --all to check everything.");
            return 1;
        }

        var targets = servers.Where(s => s.Enabled)
            .Where(s => options.Server == null || s.Name.Equals(options.Server, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (targets.Count == 0)
        {
            output.WriteLine("No matching enabled targets.");
            return 1;
        }

        var files = LocalFiles(settings, options.Prefix);
        if (files.Count == 0)
        {
            // A typo'd prefix must not read as a clean fleet.
            output.WriteLine($"Nothing to verify: no watched file under {settings.WatchDirectory} matches"
                + (options.Prefix == null ? "." : $" the prefix '{options.Prefix}' (prefixes are case-sensitive)."));
            return 1;
        }

        var local = files.ToDictionary(p => p, p =>
        {
            var full = Path.Combine(settings.WatchDirectory, p);
            return (Size: new FileInfo(full).Length, Md5: BatchSnapshot.Md5Hex(full));
        });
        output.WriteLine($"Verifying {files.Count} file(s) against {targets.Count} target(s). Read-only.");

        var distributor = new SftpDistributorService(
            loggers.CreateLogger<SftpDistributorService>(),
            Microsoft.Extensions.Options.Options.Create(settings),
            Microsoft.Extensions.Options.Options.Create(targets));

        var drift = 0;
        var notChecked = 0;
        var pairsChecked = 0;
        foreach (var server in targets)
        {
            var mine = files.Where(server.Accepts).ToList();
            if (mine.Count == 0)
            {
                output.WriteLine($"{server.Name}: 0 checked, its filter takes none of these files");
                continue;
            }
            string? rejected = null;
            try
            {
                using var client = distributor.CreateSftpClient(server, fp => rejected = fp);
                client.Connect();
                var counts = new Dictionary<DriftKind, int>();
                foreach (var path in mine)
                {
                    var remote = SftpDistributorService.BuildRemotePath(server.RemoteBasePath, path);
                    var exists = client.Exists(remote);
                    var size = exists ? client.GetAttributes(remote).Size : -1;
                    var kind = Classify(local[path].Size, local[path].Md5, exists, size, () =>
                    {
                        using var stream = client.OpenRead(remote);
                        return Convert.ToHexString(MD5.HashData(stream)).ToLowerInvariant();
                    });
                    counts[kind] = counts.GetValueOrDefault(kind) + 1;
                    if (kind != DriftKind.Ok)
                    {
                        drift++;
                        output.WriteLine($"DRIFT\t{server.Name}\t{kind.ToString().ToUpperInvariant()}\t{path}");
                    }
                }
                client.Disconnect();
                pairsChecked += mine.Count;
                output.WriteLine($"{server.Name}: {mine.Count} checked, " +
                    string.Join(", ", counts.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key.ToString().ToLowerInvariant()} {kv.Value}")));
            }
            catch (Exception ex)
            {
                notChecked++;
                var why = rejected != null ? $"host key refused (offered SHA256:{rejected})" : ex.Message;
                output.WriteLine($"ERROR\t{server.Name}\tnot checked: {why}");
            }
        }

        output.WriteLine($"Done: {pairsChecked} pair(s) checked, {drift} drifted, {notChecked} target(s) not checked.");
        if (notChecked == 0 && pairsChecked == 0)
        {
            output.WriteLine("No target accepts any of those files, so nothing was compared.");
            return 1;
        }
        return notChecked > 0 ? 1 : drift > 0 ? 2 : 0;
    }
}
