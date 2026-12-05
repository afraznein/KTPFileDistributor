using KTPFileDistributor.Models;

namespace KTPFileDistributor.Services;

/// <summary>
/// The md5 each target last confirmed for each path. A Changed event whose bytes a target already
/// holds is an attribute change (chmod, chown, touch), not a reason to send the file again.
/// </summary>
public class LastSentStore
{
    public sealed class Entry
    {
        public string Path { get; set; } = string.Empty;
        public string Md5 { get; set; } = string.Empty;
        public List<string> Targets { get; set; } = new();
    }

    private readonly string _file;
    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _entries;

    public LastSentStore(string file, Action<string>? onUnreadable = null)
    {
        _file = file;
        _entries = StateFiles.LoadOrDefault(file, () => new List<Entry>(), onUnreadable)
            .GroupBy(e => e.Path)
            .ToDictionary(g => g.Key, g => g.Last());
    }

    public int Count
    {
        get { lock (_lock) return _entries.Count; }
    }

    /// <summary>True once any target has confirmed some bytes for this path.</summary>
    public bool Knows(string path)
    {
        lock (_lock) return _entries.ContainsKey(path);
    }

    public bool Holds(string path, string server, string? md5)
    {
        if (string.IsNullOrEmpty(md5))
            return false;
        lock (_lock)
            return _entries.TryGetValue(path, out var e)
                && string.Equals(e.Md5, md5, StringComparison.OrdinalIgnoreCase)
                && e.Targets.Contains(server);
    }

    /// <summary>
    /// Folds in what landed. Only one md5 is kept per path: when new bytes land, targets still
    /// holding the old bytes are forgotten, which costs at most one extra send, never a skipped one.
    /// </summary>
    public void Record(DistributionResult result)
    {
        var files = result.Files.ToDictionary(f => f.RelativePath);
        lock (_lock)
        {
            var changed = false;
            foreach (var server in result.ServerResults.Where(s => !s.Skipped))
            {
                var failed = server.FailedFiles.ToHashSet();
                foreach (var path in server.Files.Where(p => !failed.Contains(p) && files.ContainsKey(p)))
                {
                    var file = files[path];
                    _entries.TryGetValue(path, out var entry);
                    if (file.Operation == FileOperation.Delete || string.IsNullOrEmpty(file.Md5))
                    {
                        if (entry != null && entry.Targets.Remove(server.ServerName))
                        {
                            if (entry.Targets.Count == 0)
                                _entries.Remove(path);
                            changed = true;
                        }
                        continue;
                    }

                    if (entry == null || !string.Equals(entry.Md5, file.Md5, StringComparison.OrdinalIgnoreCase))
                    {
                        entry = new Entry { Path = path, Md5 = file.Md5 };
                        _entries[path] = entry;
                        changed = true;
                    }
                    if (!entry.Targets.Contains(server.ServerName))
                    {
                        entry.Targets.Add(server.ServerName);
                        changed = true;
                    }
                }
            }
            if (changed)
                Save();
        }
    }

    private void Save() => StateFiles.Save(_file, _entries.Values.OrderBy(e => e.Path, StringComparer.Ordinal).ToList());
}
