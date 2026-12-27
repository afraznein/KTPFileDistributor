using KTPFileDistributor.Models;

namespace KTPFileDistributor.Services;

/// <summary>
/// (target, path) pairs that did not land, kept on disk and retried until they do. A newer
/// batch that lands the same pair clears it.
/// </summary>
public class RetryQueue
{
    public sealed class Entry
    {
        public string Server { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public FileOperation Operation { get; set; }
        public DateTime FirstFailedUtc { get; set; }
        public DateTime LastFailedUtc { get; set; }
        public int Failures { get; set; }

        /// <summary>
        /// A red embed has already named this pair. Kept on disk so a restart does not alert again.
        /// </summary>
        public bool Alerted { get; set; }

        public RetryPair ToPair() => new(Server, Path, Operation, Failures, FirstFailedUtc);
    }

    public sealed record Transitions(List<RetryPair> FirstFailures, List<RetryPair> Recovered);

    private readonly string _file;
    private readonly object _lock = new();
    private readonly Dictionary<(string Server, string Path), Entry> _entries;

    public RetryQueue(string file, Action<string>? onUnreadable = null)
    {
        _file = file;
        _entries = StateFiles.LoadOrDefault(file, () => new List<Entry>(), onUnreadable)
            .GroupBy(e => (e.Server, e.Path))
            .ToDictionary(g => g.Key, g => g.First());
    }

    public int Count
    {
        get { lock (_lock) return _entries.Count; }
    }

    public IReadOnlyList<Entry> All()
    {
        lock (_lock) return _entries.Values.OrderBy(e => e.FirstFailedUtc).ToList();
    }

    public bool Contains(string server, string path, FileOperation op)
    {
        lock (_lock)
            return _entries.TryGetValue((server, path), out var e) && e.Operation == op;
    }

    /// <summary>
    /// Folds a batch's outcome in: a pair that failed is added or bumped, a pair that landed is cleared.
    /// Only a retry batch reports transitions; every other kind posts its own embed for the whole
    /// batch, so its failures count as alerted.
    /// </summary>
    /// <param name="unsent">
    /// Uploads no target was given because the file could not be snapshotted; each is a failed pair.
    /// </param>
    public Transitions Record(DistributionResult result, DateTime nowUtc,
        IReadOnlyCollection<(string Server, string Path)>? unsent = null)
    {
        var ops = result.Files.ToDictionary(f => f.RelativePath, f => f.Operation);
        var postsOwnEmbed = result.Kind != "retry";
        var firstFailures = new List<RetryPair>();
        var recovered = new List<RetryPair>();
        lock (_lock)
        {
            var changed = false;
            foreach (var (serverName, path) in unsent ?? Array.Empty<(string, string)>())
            {
                Fail(serverName, path, FileOperation.Upload);
                changed = true;
            }
            foreach (var server in result.ServerResults.Where(s => !s.Skipped))
            {
                var failed = server.FailedFiles.ToHashSet();
                foreach (var path in server.Files)
                {
                    var key = (server.ServerName, path);
                    if (!failed.Contains(path))
                    {
                        if (_entries.Remove(key, out var landed))
                        {
                            changed = true;
                            if (landed.Alerted && !postsOwnEmbed)
                                recovered.Add(landed.ToPair());
                        }
                        continue;
                    }

                    Fail(server.ServerName, path, ops[path]);
                    changed = true;
                }
            }
            if (changed)
                Save();
        }
        return new Transitions(firstFailures, recovered);

        void Fail(string serverName, string path, FileOperation op)
        {
            var key = (serverName, path);
            if (!_entries.TryGetValue(key, out var entry) || entry.Operation != op)
            {
                entry = new Entry { Server = serverName, Path = path, Operation = op, FirstFailedUtc = nowUtc };
                _entries[key] = entry;
            }
            entry.LastFailedUtc = nowUtc;
            entry.Failures++;
            if (!entry.Alerted)
            {
                entry.Alerted = true;
                if (!postsOwnEmbed)
                    firstFailures.Add(entry.ToPair());
            }
        }
    }

    /// <summary>
    /// Drops pairs that can no longer land or no longer should: a later event overtook them,
    /// the target left servers.json, or the path is now filtered out for that target.
    /// </summary>
    public List<Entry> Drop(Func<Entry, bool> stale)
    {
        lock (_lock)
        {
            var gone = _entries.Where(kv => stale(kv.Value)).ToList();
            foreach (var kv in gone)
                _entries.Remove(kv.Key);
            if (gone.Count > 0)
                Save();
            return gone.Select(kv => kv.Value).ToList();
        }
    }

    private void Save() => StateFiles.Save(_file, _entries.Values.OrderBy(e => e.FirstFailedUtc).ToList());
}
