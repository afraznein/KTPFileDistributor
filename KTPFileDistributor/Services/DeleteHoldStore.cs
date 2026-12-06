namespace KTPFileDistributor.Services;

/// <summary>
/// Deletes waiting out their hold. Kept on disk so a restart inside the hold neither loses
/// the delete nor applies it early.
/// </summary>
public class DeleteHoldStore
{
    public sealed class Hold
    {
        public string Path { get; set; } = string.Empty;
        public DateTime HeldAtUtc { get; set; }
        public DateTime DueUtc { get; set; }
    }

    private readonly string _file;
    private readonly object _lock = new();
    private readonly Dictionary<string, Hold> _holds;

    public DeleteHoldStore(string file, Action<string>? onUnreadable = null)
    {
        _file = file;
        _holds = StateFiles.LoadOrDefault(file, () => new List<Hold>(), onUnreadable)
            .GroupBy(h => h.Path)
            .ToDictionary(g => g.Key, g => g.OrderBy(h => h.DueUtc).First());
    }

    public int Count
    {
        get { lock (_lock) return _holds.Count; }
    }

    public Hold? Get(string path)
    {
        lock (_lock) return _holds.TryGetValue(path, out var h) ? h : null;
    }

    public IReadOnlyList<Hold> All()
    {
        lock (_lock) return _holds.Values.OrderBy(h => h.DueUtc).ToList();
    }

    /// <summary>
    /// Holds a delete. A path already held keeps its original due time, so repeated delete
    /// events cannot push it back forever.
    /// </summary>
    public Hold Add(string path, DateTime nowUtc, TimeSpan hold)
    {
        lock (_lock)
        {
            if (!_holds.TryGetValue(path, out var existing))
            {
                existing = new Hold { Path = path, HeldAtUtc = nowUtc, DueUtc = nowUtc + hold };
                _holds[path] = existing;
                Save();
            }
            return existing;
        }
    }

    public bool Cancel(string path)
    {
        lock (_lock)
        {
            if (!_holds.Remove(path))
                return false;
            Save();
            return true;
        }
    }

    /// <summary>
    /// Every hold whose time has come. They stay in the store until <see cref="Remove"/>, so a
    /// release that is interrupted is repeated rather than lost.
    /// </summary>
    public IReadOnlyList<Hold> Due(DateTime nowUtc)
    {
        lock (_lock)
            return _holds.Values.Where(h => h.DueUtc <= nowUtc).OrderBy(h => h.DueUtc).ToList();
    }

    /// <summary>True while this exact hold is still the one stored for its path.</summary>
    public bool IsCurrent(Hold hold)
    {
        lock (_lock)
            return _holds.TryGetValue(hold.Path, out var h) && Same(h, hold);
    }

    /// <summary>
    /// Removes these holds and returns the ones that were still stored. A path cancelled and held
    /// again since keeps its new hold.
    /// </summary>
    public IReadOnlyList<Hold> Remove(IEnumerable<Hold> holds)
    {
        lock (_lock)
        {
            var removed = holds.Where(h => _holds.TryGetValue(h.Path, out var stored) && Same(stored, h)).ToList();
            if (removed.Count == 0)
                return removed;
            foreach (var h in removed)
                _holds.Remove(h.Path);
            Save();
            return removed;
        }
    }

    private static bool Same(Hold a, Hold b) => a.HeldAtUtc == b.HeldAtUtc && a.DueUtc == b.DueUtc;

    private void Save() => StateFiles.Save(_file, _holds.Values.OrderBy(h => h.DueUtc).ToList());
}
