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

        /// <summary>
        /// When Discord accepted this hold's warning. Null means nobody has been told, so the delete
        /// must not be applied; <see cref="DueUtc"/> is then only the earliest it could have been due.
        /// </summary>
        public DateTime? AnnouncedAtUtc { get; set; }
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

    /// <summary>Holds whose warning has not been accepted yet.</summary>
    public IReadOnlyList<Hold> Unannounced()
    {
        lock (_lock)
            return _holds.Values.Where(h => h.AnnouncedAtUtc == null).OrderBy(h => h.HeldAtUtc).ToList();
    }

    /// <summary>
    /// Starts the clock of the holds a warning named: people get the whole hold after being told.
    /// One already announced, cancelled, or placed again since keeps what it has.
    /// </summary>
    public void MarkAnnounced(IEnumerable<Hold> holds, DateTime nowUtc, TimeSpan hold)
    {
        lock (_lock)
        {
            var changed = false;
            foreach (var h in holds)
            {
                if (!_holds.TryGetValue(h.Path, out var stored) || !Same(stored, h) || stored.AnnouncedAtUtc != null)
                    continue;
                _holds[h.Path] = new Hold
                {
                    Path = h.Path, HeldAtUtc = h.HeldAtUtc, DueUtc = nowUtc + hold, AnnouncedAtUtc = nowUtc
                };
                changed = true;
            }
            if (changed)
                Save();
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
