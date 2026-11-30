using MediaServer.Api.Catalogs;
using MediaServer.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace MediaServer.Api.Remux;

/// <summary>
/// Decides which sources want an index, builds them, and clears away the ones nothing points at any more.
///
/// The walk gets through about 105 MB of source per second off the spinning disk in production — roughly
/// three minutes for a 20 GB film. That is a traversal rate over the file's length, not a device
/// benchmark: payloads are seeked past, and the bytes actually read are not counted. Either way it is far
/// too long to run on a playback request:
/// <see cref="RemuxIndexWorker"/> drives it in the background, and a viewer who presses play either finds an
/// index waiting or is told the source is not ready yet.
/// </summary>
public sealed class RemuxIndexService(
    MediaServerDbContext database,
    ICatalogPathSandbox sandbox,
    RemuxIndexStore store,
    ILogger<RemuxIndexService> logger,
    IndexingProgress? progress = null)
{
    /// <summary>
    /// Containers whose samples an MP4 can reference. Only Matroska for now: an MP4 source is already
    /// playable as it stands and has nothing to gain, and the rest of the list would each need their own
    /// walker.
    /// </summary>
    private static readonly HashSet<string> Indexable =
        new(StringComparer.OrdinalIgnoreCase) { "mkv", "webm", "mka" };

    /// <summary>Whether a container is one this can walk at all, which decides "not yet" from "never".</summary>
    internal static bool IsIndexable(string? container) => container is not null && Indexable.Contains(container);

    /// <summary>
    /// Something that wants an index, keyed by whatever owns it: a media source, or the stream row of a
    /// sidecar file. Both are Guids and the store does not care which, so an external dub is indexed the
    /// same way its video is.
    /// </summary>
    internal sealed record Candidate(Guid Key, string AbsolutePath, Guid ItemId = default, Guid SourceId = default, Guid? StreamId = null);

    /// <summary>
    /// Sources that ought to have an index and do not — visible, present on disk, and either never built
    /// or built against a file that has since changed.
    /// </summary>
    internal async Task<IReadOnlyList<Candidate>> PendingAsync(int limit, CancellationToken cancellationToken)
    {
        var pending = new List<Candidate>();
        foreach (var candidate in await IndexableAsync(cancellationToken))
        {
            if (store.IsCurrent(candidate.Key, candidate.AbsolutePath))
            {
                progress?.Observe(candidate.Key, "ready");
                continue;
            }

            progress?.Observe(candidate.Key, "waiting");
            pending.Add(candidate);
            if (pending.Count >= limit)
            {
                break;
            }
        }

        return pending;
    }

    /// <summary>Walks one source and stores the result. Returns false when there is nothing to walk.</summary>
    internal async Task<bool> BuildAsync(Candidate candidate, CancellationToken cancellationToken)
    {
        using var writer = store.TryWrite(candidate.Key);
        if (writer is null) return false;

        try
        {
            progress?.Start(candidate);
            var started = TimeProvider.System.GetTimestamp();
            MatroskaIndex index;
            await using (var stream = new FileStream(
                candidate.AbsolutePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 64 * 1024, useAsync: false))
            {
                index = await Task.Run(() => MatroskaIndexer.Build(stream, cancellationToken,
                    (position, length) => progress?.Report(candidate.Key, position, length)), cancellationToken);
            }

            if (index.Tracks.Count == 0)
            {
                progress?.Finish(candidate.Key, "failed");
                logger.LogDebug("No tracks in {Path}; not indexing it.", candidate.AbsolutePath);
                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (progress is not null && !progress.IsUnchanged(candidate.Key))
            {
                progress.Finish(candidate.Key, "waiting");
                return false;
            }
            progress?.Finish(candidate.Key, "saving");
            store.Save(candidate.Key, candidate.AbsolutePath, index);
            progress?.Finish(candidate.Key, "ready");

            // Everything needed to answer the two questions this log exists for: whether the walk is bound
            // by the disk it reads (bytes and rate, which the elapsed time alone could not say), and which
            // codecs are being passed over (named, so the next reader does not have to infer them from a
            // sample count the way the first one had to).
            var elapsed = TimeProvider.System.GetElapsedTime(started);
            var walked = index.Tracks.Where(RemuxCodecs.WantsSamples).ToList();
            logger.LogInformation(
                "Indexed {Path} in {Elapsed:F1}s: {Bytes} bytes at {Rate:F0} MB/s, "
                + "{Walked}/{Tracks} tracks, {Samples} samples; skipped {Skipped}.",
                candidate.AbsolutePath,
                elapsed.TotalSeconds,
                index.SourceLength,
                index.SourceLength / Math.Max(0.001, elapsed.TotalSeconds) / (1024 * 1024),
                walked.Count,
                index.Tracks.Count,
                walked.Sum(track => track.Samples.Count),
                Skipped(index));
            return true;
        }
        catch (OperationCanceledException)
        {
            progress?.Finish(candidate.Key, "waiting");
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A file that vanished or is being written to is a normal thing to meet mid-scan; the next
            // pass picks it up.
            progress?.Finish(candidate.Key, "failed");
            logger.LogDebug(exception, "Could not index {Path}.", candidate.AbsolutePath);
            return false;
        }
        catch
        {
            progress?.Finish(candidate.Key, "failed");
            throw;
        }
    }

    /// <summary>
    /// The codecs whose samples were passed over, counted by codec — <c>A_TRUEHD x1, A_DTS x3</c>. This is
    /// the difference between knowing a file has fifty tracks and knowing what they are.
    /// </summary>
    private static string Skipped(MatroskaIndex index)
    {
        var groups = index.Tracks
            .Where(track => !RemuxCodecs.WantsSamples(track))
            .GroupBy(track => string.IsNullOrEmpty(track.CodecId) ? "unnamed" : track.CodecId)
            .OrderByDescending(group => group.Count())
            .ThenBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => $"{group.Key} x{group.Count()}")
            .ToList();

        return groups.Count > 0 ? string.Join(", ", groups) : "nothing";
    }

    /// <summary>
    /// Deletes index files whose media source is gone. Indexes live outside the database, so nothing else
    /// removes them when a title is deleted, and a library that churns would otherwise accumulate them.
    /// </summary>
    internal async Task<int> PruneAsync(CancellationToken cancellationToken)
    {
        var live = await OwnedIndexKeysAsync(cancellationToken);

        var removed = 0;
        foreach (var stored in store.Stored())
        {
            if (live.Contains(stored))
            {
                continue;
            }

            using var writer = store.TryWrite(stored);
            if (writer is null) continue;
            store.Delete(stored);
            removed++;
        }

        if (removed > 0)
        {
            logger.LogInformation("Removed {Count} orphaned remux indexes.", removed);
        }

        return removed;
    }

    internal async Task<bool> HasIndexOwnerAsync(Guid key, CancellationToken cancellationToken)
        => await database.MediaSources.AnyAsync(source => source.Id == key, cancellationToken)
            || await database.MediaStreams.AnyAsync(stream => stream.Id == key && stream.IsExternal, cancellationToken);

    internal async Task<HashSet<Guid>> OwnedIndexKeysAsync(CancellationToken cancellationToken)
    {
        // A source or external sidecar row remains an owner even when its mount is offline.
        var live = await database.MediaSources.AsNoTracking().Select(source => source.Id).ToHashSetAsync(cancellationToken);
        live.UnionWith(await database.MediaStreams.AsNoTracking().Where(stream => stream.IsExternal)
            .Select(stream => stream.Id).ToListAsync(cancellationToken));
        return live;
    }

    internal async Task<List<Candidate>> IndexableAsync(CancellationToken cancellationToken, Guid? onlyKey = null)
    {
        var candidates = new List<Candidate>();
        Guid? sidecarOwner = null;
        if (onlyKey is { } key)
        {
            sidecarOwner = await database.MediaStreams.AsNoTracking()
                .Where(stream => stream.Id == key && stream.IsExternal && stream.StreamType == StreamType.Audio && stream.ExternalPath != null)
                .Select(stream => (Guid?)stream.MediaSourceId).SingleOrDefaultAsync(cancellationToken);
        }
        var catalogs = await database.Catalogs.AsNoTracking()
            .ToDictionaryAsync(catalog => catalog.Id, cancellationToken);

        // Unpublished and tombstoned items are invisible everywhere else on the native surface, and an
        // index for one would be work nobody can reach.
        var rows = await database.MediaSources.AsNoTracking()
            .Join(database.MediaItems.AsNoTracking(), source => source.MediaItemId, item => item.Id,
                (source, item) => new
                {
                    source.Id,
                    source.MediaItemId,
                    source.Container,
                    source.Path,
                    item.CatalogId,
                    item.PublicId,
                    item.RemovedAt,
                })
            .Where(row => row.PublicId != null && row.RemovedAt == null && row.CatalogId != null
                && (onlyKey == null || row.Id == onlyKey || row.Id == sidecarOwner))
            .ToListAsync(cancellationToken);

        var visible = new HashSet<Guid>();
        foreach (var row in rows)
        {
            visible.Add(row.Id);
            if (onlyKey is not null && row.Id != onlyKey || !Indexable.Contains(row.Container) ||
                !catalogs.TryGetValue(row.CatalogId!.Value, out var catalog) ||
                !sandbox.TryResolve(catalog, row.Path, out var absolute) ||
                !File.Exists(absolute))
            {
                continue;
            }

            candidates.Add(new Candidate(row.Id, absolute, row.MediaItemId, row.Id));
        }

        // Sidecar dubs. An external audio track is a second Matroska file, and playing one means
        // referencing its samples beside the video's — which needs an index of its own, built here rather
        // than on the request that wants it.
        var ownerBySourceId = rows
            .Where(row => row.CatalogId is not null)
            .ToDictionary(row => row.Id, row => (CatalogId: row.CatalogId!.Value, row.MediaItemId));

        var sidecars = await database.MediaStreams.AsNoTracking()
            .Where(stream => stream.IsExternal
                && stream.StreamType == StreamType.Audio
                && stream.ExternalPath != null && (onlyKey == null || stream.Id == onlyKey))
            .Select(stream => new { stream.Id, stream.MediaSourceId, stream.ExternalPath })
            .ToListAsync(cancellationToken);

        foreach (var sidecar in sidecars)
        {
            if (!visible.Contains(sidecar.MediaSourceId)
                || !ownerBySourceId.TryGetValue(sidecar.MediaSourceId, out var owner)
                || !catalogs.TryGetValue(owner.CatalogId, out var catalog)
                || !IsIndexable(Path.GetExtension(sidecar.ExternalPath!).TrimStart('.'))
                || !sandbox.TryResolve(catalog, sidecar.ExternalPath!, out var absolute)
                || !File.Exists(absolute))
            {
                continue;
            }

            candidates.Add(new Candidate(
                sidecar.Id, absolute, owner.MediaItemId, sidecar.MediaSourceId, sidecar.Id));
        }

        return candidates;
    }
}
