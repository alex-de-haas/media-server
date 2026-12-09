using System.Xml.Linq;
using MediaServer.Api.Configuration;

namespace MediaServer.Api.Discovery;

public sealed record JackettTracker(string Id, string Name);
internal sealed class ReleaseSourceChangedException : Exception;

public sealed class JackettClient(HttpClient http)
{
    private sealed record Indexer(JackettTracker Tracker, XElement? Capabilities);

    internal static bool IsTrackerId(string? id) => id is { Length: > 0 and <= 128 }
        && char.IsAsciiLetterOrDigit(id[0])
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
        && !string.Equals(id, "all", StringComparison.OrdinalIgnoreCase);

    internal TorznabSource LegacySource(IConfiguration configuration) => new(http, configuration);

    private TorznabSource Feed(Uri baseUrl, string id, string apiKey)
    {
        // Build paths locally. The indexer metadata contains external tracker URLs, which
        // must never receive the Jackett key. Keep the operator's reverse-proxy path.
        var uri = new Uri($"{baseUrl.AbsoluteUri.TrimEnd('/')}/api/v2.0/indexers/{id}/results/torznab/api");
        return new TorznabSource(http, uri, apiKey);
    }

    public async Task<IReadOnlyList<JackettTracker>> ListTrackersAsync(Uri baseUrl, string apiKey, CancellationToken ct)
        => (await ReadIndexersAsync(baseUrl, apiKey, ct)).Select(i => i.Tracker).ToArray();

    private async Task<IReadOnlyList<Indexer>> ReadIndexersAsync(Uri baseUrl, string apiKey, CancellationToken ct)
    {
        var root = await Feed(baseUrl, "all", apiKey).QueryXmlAsync(new()
        {
            ["t"] = "indexers",
            ["configured"] = "true",
        }, ct);
        if (root.Name != "indexers")
            throw new ContentSourceException("Jackett returned an invalid list of indexers. Check its base address.");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<Indexer>();
        foreach (var item in root.Elements("indexer"))
        {
            var id = (string?)item.Attribute("id");
            if (!IsTrackerId(id) || string.Equals((string?)item.Attribute("configured"), "false", StringComparison.OrdinalIgnoreCase)
                || !seen.Add(id!))
                continue;
            var title = ((string?)item.Element("title"))?.Trim();
            list.Add(new Indexer(new JackettTracker(id!, title is { Length: > 0 and <= 256 } ? title : id!), item.Element("caps")));
        }
        return list.OrderBy(i => i.Tracker.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal async Task<SourceSearchResult> SearchAsync(JackettConnection connection, string title,
        int? year, int? tmdbId, string? imdbId, CancellationToken ct)
    {
        if (!connection.All && connection.SelectedIds.Count == 0) return new(false, [], []);
        var indexers = await ReadIndexersAsync(connection.BaseUrl, connection.ApiKey, ct);
        if (connection.All && indexers.Count == 0) return new(false, [], []);
        var selected = connection.SelectedIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var enabled = indexers.Where(i => connection.All || selected.Contains(i.Tracker.Id)).ToArray();
        var failures = connection.All ? new List<string>() :
            selected.Except(indexers.Select(i => i.Tracker.Id), StringComparer.OrdinalIgnoreCase).ToList();
        var results = new IReadOnlyList<FoundRelease>?[enabled.Length];

        // Two slow indexers should neither monopolize the upstream nor cause an
        // arbitrarily long chain of timeouts on a large installation.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            await Parallel.ForEachAsync(Enumerable.Range(0, enabled.Length),
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = budget.Token },
                async (index, token) =>
                {
                    var entry = enabled[index];
                    var feed = Feed(connection.BaseUrl, entry.Tracker.Id, connection.ApiKey);
                    try
                    {
                        var releases = entry.Capabilities is { } caps
                            ? await feed.SearchAsync(caps, title, year, tmdbId, imdbId, token)
                            : await feed.SearchAsync(title, year, tmdbId, imdbId, token);
                        var origin = new ReleaseOrigin(connection.Revision, entry.Tracker.Id);
                        results[index] = releases.Select(r => r with { Origin = origin, Source = entry.Tracker.Name }).ToArray();
                    }
                    catch (ContentSourceException)
                    {
                        // Null entries are reported below, including trackers skipped on timeout.
                    }
                });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested) { }
        ct.ThrowIfCancellationRequested();

        for (var index = 0; index < enabled.Length; index++)
            if (results[index] == null) failures.Add(enabled[index].Tracker.Name);
        if (failures.Count > 0 && results.All(group => group == null))
            throw new ContentSourceException("None of the selected Jackett indexers could be searched. Check their status in Jackett.");

        // Interleave in feed order so a single prolific indexer cannot fill the whole dialog.
        var matches = results.OfType<IReadOnlyList<FoundRelease>>()
            .SelectMany(group => group.Select((release, rank) => (release, rank)))
            .OrderBy(item => item.rank).Select(item => item.release)
            .DistinctBy(release => release.DownloadUri).Take(100).ToArray();
        return new(true, matches, failures);
    }

    internal Task<ReleasePayload> ResolveAsync(JackettConnection connection, FoundRelease release, CancellationToken ct)
    {
        if (release.Origin is not { } origin || origin.Revision != connection.Revision
            || !IsTrackerId(origin.TrackerId)
            || (!connection.All && !connection.SelectedIds.Contains(origin.TrackerId, StringComparer.OrdinalIgnoreCase)))
            throw new ReleaseSourceChangedException();
        return Feed(connection.BaseUrl, origin.TrackerId, connection.ApiKey).ResolveAsync(release, ct);
    }
}
