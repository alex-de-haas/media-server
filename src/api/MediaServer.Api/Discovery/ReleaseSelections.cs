namespace MediaServer.Api.Discovery;

public sealed record ReleaseResult(Guid Id, string Title, string Source, string? Quality, long? SizeBytes, int? Seeders,
    string? DetailsUrl);

/// <summary>Short-lived, server-side selections. Download links can contain provider credentials.</summary>
internal sealed class ReleaseSelections(TimeProvider clock)
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);
    internal const int Capacity = 1024;
    private readonly Dictionary<Guid, Selection> _byId = new();
    private readonly Dictionary<(ReleaseOrigin?, Uri, bool MovieOnly), LinkedListNode<Selection>> _bySourceAndUri = new();
    private readonly LinkedList<Selection> _oldestFirst = new();
    private readonly object _sync = new();

    internal IReadOnlyList<ReleaseResult> Remember(IReadOnlyList<FoundRelease> releases, bool movieOnly = true)
    {
        lock (_sync)
        {
            var now = clock.GetUtcNow();
            RemoveExpired(now);
            List<ReleaseResult> results = [];
            foreach (var release in releases.DistinctBy(release => release.DownloadUri).Take(100))
            {
                var key = (release.Origin, release.DownloadUri, movieOnly);
                if (_bySourceAndUri.TryGetValue(key, out var node))
                {
                    _oldestFirst.Remove(node);
                    _oldestFirst.AddLast(node);
                    node.Value.ExpiresAt = now + Lifetime;
                }
                else
                {
                    // The same release can be selected in both flows. Serialize the intake attempts
                    // without giving a movie selection permission to use a series or anime catalog.
                    var other = _bySourceAndUri.GetValueOrDefault((release.Origin, release.DownloadUri, !movieOnly));
                    if (_byId.Count == Capacity) RemoveOldest();
                    node = _oldestFirst.AddLast(new Selection(release, now + Lifetime, movieOnly, other?.Value.GrabGate ?? new(1, 1)));
                    _byId.Add(node.Value.Id, node.Value);
                    _bySourceAndUri.Add(key, node);
                }
                results.Add(new(node.Value.Id, release.Title, release.Source, release.Quality, release.SizeBytes,
                    release.Seeders, release.DetailsUri?.AbsoluteUri));
            }
            return results;
        }
    }

    internal Selection? Find(Guid id)
    {
        lock (_sync)
        {
            RemoveExpired(clock.GetUtcNow());
            return _byId.GetValueOrDefault(id);
        }
    }

    private void RemoveExpired(DateTimeOffset now)
    {
        while (_oldestFirst.First is { } first && first.Value.ExpiresAt <= now) RemoveOldest();
    }

    private void RemoveOldest()
    {
        var oldest = _oldestFirst.First!.Value;
        _oldestFirst.RemoveFirst();
        _byId.Remove(oldest.Id);
        _bySourceAndUri.Remove((oldest.Release.Origin, oldest.Release.DownloadUri, oldest.MovieOnly));
    }

    internal sealed class Selection(FoundRelease release, DateTimeOffset expiresAt, bool movieOnly, SemaphoreSlim grabGate)
    {
        internal Guid Id { get; } = Guid.NewGuid();
        internal FoundRelease Release { get; } = release;
        internal DateTimeOffset ExpiresAt { get; set; } = expiresAt;
        internal bool MovieOnly { get; } = movieOnly;
        internal SemaphoreSlim GrabGate { get; } = grabGate;
        internal (Guid CatalogId, Guid DownloadId)? Grabbed { get; set; }
    }
}
