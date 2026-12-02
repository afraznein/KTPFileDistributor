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
    }

    private readonly string _file;
    private readonly object _lock = new();
    private readonly Dictionary<(string Server, string Path), Entry> _entries;

    public RetryQueue(string file)
    {
        _file = file;
        _entries = StateFiles.LoadOrDefault(file, () => new List<Entry>())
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
    /// </summary>
    public void Record(DistributionResult result, DateTime nowUtc)
    {
        var ops = result.Files.ToDictionary(f => f.RelativePath, f => f.Operation);
        lock (_lock)
        {
            var changed = false;
            foreach (var server in result.ServerResults.Where(s => !s.Skipped))
            {
                var failed = server.FailedFiles.ToHashSet();
                foreach (var path in server.Files)
                {
                    var key = (server.ServerName, path);
                    if (!failed.Contains(path))
                    {
                        changed |= _entries.Remove(key);
                        continue;
                    }

                    if (!_entries.TryGetValue(key, out var entry) || entry.Operation != ops[path])
                    {
                        entry = new Entry { Server = server.ServerName, Path = path, Operation = ops[path], FirstFailedUtc = nowUtc };
                        _entries[key] = entry;
                    }
                    entry.LastFailedUtc = nowUtc;
                    entry.Failures++;
                    changed = true;
                }
            }
            if (changed)
                Save();
        }
    }

    /// <summary>
    /// Drops pairs a later event has overtaken (the local file now calls for the other
    /// operation) or whose target is no longer configured.
    /// </summary>
    public int Drop(Func<Entry, bool> stale)
    {
        lock (_lock)
        {
            var gone = _entries.Where(kv => stale(kv.Value)).Select(kv => kv.Key).ToList();
            foreach (var key in gone)
                _entries.Remove(key);
            if (gone.Count > 0)
                Save();
            return gone.Count;
        }
    }

    private void Save() => StateFiles.Save(_file, _entries.Values.OrderBy(e => e.FirstFailedUtc).ToList());
}
