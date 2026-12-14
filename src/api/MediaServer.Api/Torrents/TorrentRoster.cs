namespace MediaServer.Api.Torrents;

/// <summary>
/// Coordinates the single event reader with concurrent add and remove requests. No network
/// operation or callback runs under the lock. A file lookup belongs to one registration,
/// even if a different manager takes over the same hash before the lookup returns.
/// </summary>
internal sealed class TorrentRoster
{
    internal sealed class Registration(TorrentSnapshot snapshot)
    {
        public string Hash { get; } = snapshot.InfoHash;
        public TorrentSnapshot Snapshot { get; set; } = snapshot;
        public IReadOnlyList<TorrentFileInfo> Files { get; set; } = [];
        public bool CompletionSent { get; set; }
        public long Revision { get; set; }
        public DateTimeOffset? PreviousAddedAt { get; init; }
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Registration> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long Revision, DateTimeOffset? AddedAt)> _removed = new(StringComparer.OrdinalIgnoreCase);
    private long _revision;
    private long _lastRefresh;

    public long Revision { get { lock (_gate) return _revision; } }

    public TorrentSnapshot? Get(string hash)
    {
        lock (_gate) return _active.GetValueOrDefault(hash)?.Snapshot;
    }

    public IReadOnlyList<TorrentSnapshot> All()
    {
        lock (_gate) return _active.Values.Select(entry => entry.Snapshot).ToList();
    }

    public IReadOnlyList<TorrentFileInfo> Files(string hash)
    {
        lock (_gate) return _active.GetValueOrDefault(hash)?.Files ?? [];
    }

    public Registration? Register(TorrentSnapshot initial, long startedAt)
    {
        lock (_gate)
        {
            var hash = initial.InfoHash;
            var removed = _removed.GetValueOrDefault(hash);
            if (removed.Revision > startedAt) return null;
            _removed.Remove(hash);
            // An event may already have supplied a newer snapshot than the POST response.
            if (!_active.TryGetValue(hash, out var entry) || initial.AddedAt > entry.Snapshot.AddedAt)
                _active[hash] = entry = new(initial) { PreviousAddedAt = removed.AddedAt };
            entry.Revision = ++_revision;
            return entry;
        }
    }

    public void Remove(string hash)
    {
        lock (_gate)
        {
            _active.Remove(hash, out var entry);
            var addedAt = entry?.Snapshot.AddedAt ?? entry?.PreviousAddedAt ?? _removed.GetValueOrDefault(hash).AddedAt;
            _removed[hash] = (++_revision, addedAt);
        }
    }

    // Only a successful, complete list is authoritative. Changes committed locally after
    // GET began take precedence over both a stale row and a stale omission.
    public IReadOnlyList<Registration> Reconcile(IReadOnlyList<TorrentSnapshot> snapshots, long startedAt)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var snapshot in snapshots)
            if (string.IsNullOrWhiteSpace(snapshot?.InfoHash) || !seen.Add(snapshot.InfoHash))
                throw new InvalidDataException("Invalid download list.");

        lock (_gate)
        {
            // Keep a deletion through the first list confirming its absence: the stream
            // opened before that list and may still hold an old frame. A later connection
            // no longer has those frames. Explicitly confirmed adds can reuse a hash now.
            foreach (var (hash, removed) in _removed.ToArray())
                if (removed.Revision <= _lastRefresh && !seen.Contains(hash)) _removed.Remove(hash);
            _lastRefresh = startedAt;

            foreach (var (hash, entry) in _active.ToArray())
                if (entry.Revision <= startedAt && !seen.Contains(hash)) Remove(hash);

            var completed = new List<Registration>();
            foreach (var snapshot in snapshots)
            {
                var hash = snapshot.InfoHash;
                if (_active.GetValueOrDefault(hash)?.Revision > startedAt ||
                    _removed.GetValueOrDefault(hash).Revision > startedAt) continue;
                if (Observe(hash, snapshot) is { Snapshot.Complete: true, CompletionSent: false } entry)
                    completed.Add(entry);
            }
            return completed;
        }
    }

    // An explicit delete suppresses delayed frames from that registration. A successful
    // POST has no AddedAt, so keep its predecessor's timestamp until a fresh frame arrives.
    public Registration? Observe(string hash, TorrentSnapshot? next)
    {
        lock (_gate)
        {
            var entry = _active.GetValueOrDefault(hash);
            if (next is null) return entry;
            if (!StringComparer.OrdinalIgnoreCase.Equals(hash, next.InfoHash)) return null;
            if (_removed.TryGetValue(hash, out var removed))
            {
                if (!(next.AddedAt > removed.AddedAt)) return null;
                _removed.Remove(hash);
            }
            if (next.AddedAt <= entry?.PreviousAddedAt) return null;
            if (entry is null || next.AddedAt > entry.Snapshot.AddedAt)
                return _active[hash] = new Registration(next);

            var old = entry.Snapshot;
            if (next.AddedAt < old.AddedAt || next.ElapsedSeconds < old.ElapsedSeconds) return null;
            if (old.Complete && !next.Complete) return null;
            // Older engines lack the timing fields. Do not rewind progress on a delayed frame.
            if (!next.Complete && next.PercentComplete < old.PercentComplete &&
                !(next.ElapsedSeconds > old.ElapsedSeconds)) return null;

            entry.Snapshot = next;
            return entry;
        }
    }

    public bool WasRemoved(string hash)
    {
        lock (_gate) return _removed.ContainsKey(hash);
    }

    public bool HasFiles(Registration entry)
    {
        lock (_gate) return _active.GetValueOrDefault(entry.Hash) == entry && entry.Files.Count > 0;
    }

    public bool StoreFiles(Registration entry, IReadOnlyList<TorrentFileInfo> files)
    {
        lock (_gate)
        {
            if (_active.GetValueOrDefault(entry.Hash) != entry) return false;
            entry.Files = files;
            return true;
        }
    }

    public bool TryComplete(Registration entry)
    {
        lock (_gate)
        {
            if (_active.GetValueOrDefault(entry.Hash) != entry || entry.CompletionSent) return false;
            entry.CompletionSent = true;
            return true;
        }
    }
}
