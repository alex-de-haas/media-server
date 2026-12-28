using MediaServer.Api.Bluray;
using MediaServer.Api.Catalogs;
using MediaServer.Api.Data;
using MediaServer.Api.Watchlist;
using MediaServer.Api.Media;
using MediaServer.Api.Sidecars;
using MediaServer.Api.Organizer;
using MediaServer.Api.Probe;
using MediaServer.Api.Torrents;
using Microsoft.EntityFrameworkCore;

namespace MediaServer.Api.Pipeline.Stages;

/// <summary>Resolves the catalog layout for a freshly added download (torrent entry only).</summary>
public sealed class IntakeStage : IPipelineStage
{
    public string Key => "intake";
    public PipelinePhase Phase => PipelinePhase.Processing;
    public int Order => 100;
    public IngestStage Stage => IngestStage.Intake;

    public bool ShouldRun(IngestContext context) => !context.Item.StagesCompleted.Contains(Key);

    public Task<StageResult> RunAsync(IngestContext context, CancellationToken cancellationToken)
    {
        context.Paths.EnsureCreated();
        return Task.FromResult(StageResult.Done);
    }
}

/// <summary>
/// Waits for engine-confirmed completion. Retains the download as staging ownership evidence;
/// releases non-seeding jobs before identify and leaves retained seeds running during publication.
/// </summary>
public sealed class DownloadStage(ICatalogPathSandbox sandbox, ITorrentEngine engine, DownloadRetentionService retention) : IPipelineStage
{
    public string Key => "download";
    public PipelinePhase Phase => PipelinePhase.Processing;
    public int Order => 200;
    public IngestStage Stage => IngestStage.Download;

    public bool ShouldRun(IngestContext context) => !context.Item.StagesCompleted.Contains(Key);

    public async Task<StageResult> RunAsync(IngestContext context, CancellationToken cancellationToken)
    {
        // Scan import enters the pipeline at identify; there is no download to wait for.
        if (context.Download is not { } download)
        {
            return StageResult.Done;
        }

        switch (download.State)
        {
            case DownloadState.Error:
                return new StageResult.Failed("Torrent entered an error state.", Retryable: false);
            case DownloadState.Queued or DownloadState.Downloading:
                return new StageResult.Deferred(TimeSpan.FromSeconds(30));

        }

        // Completed / StoppedSeeding: the transfer reports done. Guard against a phantom completion before
        // the irreversible hand-off: a torrent can report complete from stale resume data with nothing on
        // the new save path, and handing off would drop the Download and strand a file-less ingest.
        if (context.SourceFiles.Count == 0)
        {
            // File list not in yet; wait for the coordinator to upsert it.
            return new StageResult.Deferred(TimeSpan.FromSeconds(15));
        }

        var anyFileOnDisk = context.SourceFiles.Any(file =>
            sandbox.TryResolve(context.Catalog, file.RelativePath, out var absolute) && BlurayPaths.Exists(absolute));
        if (!anyFileOnDisk)
        {
            return new StageResult.Failed(
                "The torrent reports complete but its files are missing on disk (likely stale resume data). " +
                "Remove it and add it again to download.", Retryable: false);
        }

        if (!download.EngineReleased && !download.StopRequested && engine.GetSnapshot(download.InfoHash)?.Complete != true)
            return new StageResult.Deferred(TimeSpan.FromSeconds(15));
        if (!download.KeepSeeding || download.StopRequested)
            await retention.ReleaseAsync(download, cancellationToken);

        // Retain the durable handle and original root through publication and cleanup.
        // Non-seeding jobs are released at Organize, before the first filesystem mutation.
        return StageResult.Done;
    }
}

/// <summary>Maps each playable source file to a movie or episode; ambiguous matches route to review.</summary>
public sealed class IdentifyStage(IdentifyService identifyService) : IPipelineStage
{
    public string Key => "identify";
    public PipelinePhase Phase => PipelinePhase.Processing;
    public int Order => 300;
    public IngestStage Stage => IngestStage.Identify;

    public bool ShouldRun(IngestContext context) => !context.Item.StagesCompleted.Contains(Key);

    public async Task<StageResult> RunAsync(IngestContext context, CancellationToken cancellationToken)
    {
        if (context.SourceFiles.Count == 0)
        {
            // Torrent metadata not in yet; the coordinator re-drives once the file list arrives.
            return new StageResult.Deferred(TimeSpan.FromSeconds(15));
        }

        var outcome = await identifyService.IdentifyAsync(
            context.Catalog, context.SourceFiles, context.Download?.Name, PinnedTargetOf(context.Item), cancellationToken);

        return outcome.AllResolved
            ? StageResult.Done
            : new StageResult.NeedsReview(
                outcome.ReviewReason ?? "Manual match required.", outcome.Candidates, outcome.ConflictCatalogId);
    }

    // The operator- or acquisition-pinned identity, or null when nothing is pinned (the default auto-identify
    // path). Requires a non-empty title as well as provider/id/kind: a partial pin (e.g. a future ACQ flow that
    // omits the title) falls back to normal identify rather than creating an empty-titled media item.
    private static TargetIdentity? PinnedTargetOf(IngestItem item) =>
        item is { TargetProvider: { } provider, TargetProviderId: { } providerId, TargetKind: { } kind, TargetTitle: { Length: > 0 } title }
            ? new TargetIdentity(provider, providerId, kind, title, item.TargetYear)
            : null;
}

/// <summary>
/// Places a release's external audio tracks and subtitles beside the library file they belong to, and
/// records them as external streams (see <see cref="SidecarPlacementService"/>). Runs after Probe because
/// the rows attach to the video's media source, and after Organize because a sidecar's name is derived
/// from the video's canonical one.
/// <para>
/// This is where ingest used to mux those tracks in. It no longer does: a track arrives as a file and stays
/// one, whether or not the transcode engine is attached, and merging is a separate operation.
/// </para>
/// </summary>
public sealed class SidecarStage(SidecarPlacementService placement) : IPipelineStage
{
    public string Key => "sidecars";
    public PipelinePhase Phase => PipelinePhase.Processing;
    public int Order => 550;
    public IngestStage Stage => IngestStage.Probe;

    public bool ShouldRun(IngestContext context) => !context.Item.StagesCompleted.Contains(Key);

    public async Task<StageResult> RunAsync(IngestContext context, CancellationToken cancellationToken)
    {
        await placement.PlaceAsync(context.SourceFiles, context.Catalog, cancellationToken);
        return StageResult.Done;
    }
}

/// <summary>Places library files by copy while seeding, or move after acknowledged engine release.</summary>
public sealed class OrganizeStage(IOrganizer organizer, MediaServerDbContext database, DownloadRetentionService retention, MediaServer.Api.IO.IFilesystemInspector filesystem, ITorrentEngine engine, ICatalogPathSandbox sandbox) : IPipelineStage
{
    public string Key => "organize";
    public PipelinePhase Phase => PipelinePhase.Processing;
    public int Order => 400;
    public IngestStage Stage => IngestStage.Organize;

    public bool ShouldRun(IngestContext context) => !context.Item.StagesCompleted.Contains(Key);

    public async Task<StageResult> RunAsync(IngestContext context, CancellationToken cancellationToken)
    {
        if (context.Download is { } download)
        {
            CatalogAccess.RequireWritable(context.Catalog);
            if (download.KeepSeeding && !download.StopRequested && engine.GetSnapshot(download.InfoHash)?.Complete != true)
                return new StageResult.Deferred(TimeSpan.FromSeconds(15));
            download.PlacementStarted = true;
            await database.SaveChangesAsync(cancellationToken);
            if (!download.KeepSeeding || download.StopRequested)
                await retention.ReleaseAsync(download, cancellationToken);
            else
            {
                var recoverable = new HashSet<Guid>();
                foreach (var file in context.SourceFiles.Where(file => CatalogPaths.IsIncoming(file.RelativePath) && file.PlacementPath != null))
                {
                    if (!sandbox.TryResolve(context.Catalog, file.PlacementPath!, out var destination))
                        throw new IOException("Cannot resolve reserved placement path.");
                    var temporary = destination + $".ingest-{file.Id:N}.partial";
                    if (File.Exists(temporary)) File.Delete(temporary);
                    // The transfer helper verifies the persisted digest before adopting this output.
                    if (file.PlacementHash is not null && File.Exists(destination)) recoverable.Add(file.Id);
                }
                var remaining = context.SourceFiles.Where(file => CatalogPaths.IsIncoming(file.RelativePath) &&
                    file.AssignmentStatus == SourceFileAssignmentStatus.Confirmed && !recoverable.Contains(file.Id)).Sum(file => file.SizeBytes);
                download.PlacementTotalBytes = context.SourceFiles.Where(file => file.AssignmentStatus is SourceFileAssignmentStatus.Confirmed or SourceFileAssignmentStatus.Sidecar).Sum(file => file.SizeBytes);
                var available = filesystem.GetAvailableFreeBytes(context.Catalog.Root);
                if (remaining > available)
                    return new StageResult.AwaitingSpace(new InsufficientPlacementSpaceException(remaining, available).Message);
            }
        }
        IReadOnlyList<OrganizedFile> organized;
        try { organized = await organizer.OrganizeAsync(context.SourceFiles, context.Catalog, cancellationToken); }
        catch (InsufficientPlacementSpaceException e) { return new StageResult.AwaitingSpace(e.Message); }
        var organizedIds = organized.Select(file => file.SourceFileId).ToHashSet();
        var unorganized = context.SourceFiles.FirstOrDefault(file =>
            file.MediaItemId is not null && BlurayPaths.IsImportable(file) &&
            !organizedIds.Contains(file.Id));
        if (unorganized is not null)
        {
            return new StageResult.Failed(
                $"Could not organize source file into the library: {unorganized.RelativePath}. Check that the file exists and retry.",
                Retryable: false);
        }
        return StageResult.Done;
    }
}

/// <summary>Probes each organized library file into media sources and streams.</summary>
public sealed class ProbeStage(IMediaProbe probe, MediaServerDbContext database) : IPipelineStage
{
    public string Key => "probe";
    public PipelinePhase Phase => PipelinePhase.Processing;
    public int Order => 500;
    public IngestStage Stage => IngestStage.Probe;

    public bool ShouldRun(IngestContext context) => !context.Item.StagesCompleted.Contains(Key);

    public async Task<StageResult> RunAsync(IngestContext context, CancellationToken cancellationToken)
    {
        // One MediaSource per organized file. An item with several files (e.g. a black-and-white and a
        // regular cut of one episode) becomes a multi-version item: every source is probed and exposed,
        // and clients render a version picker keyed by MediaSourceId.
        var assignedFiles = context.SourceFiles
            .Where(file => file.MediaItemId is not null && BlurayPaths.IsImportable(file));

        foreach (var sourceFile in assignedFiles)
        {
            if (CatalogPaths.IsIncoming(sourceFile.RelativePath))
            {
                return new StageResult.Failed(
                    $"Source file is still in download staging: {sourceFile.RelativePath}. Organize it into the library before retrying.",
                    Retryable: false);
            }

            var mediaItemId = sourceFile.MediaItemId!.Value;
            var absolute = Path.Combine(context.Catalog.Root, sourceFile.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!BlurayPaths.Exists(absolute))
            {
                // A Windows-backed mount can briefly hide a renamed download until
                // the last open handle closes. Resume at Probe with the existing
                // retry budget, without repeating placement or accepting a missing file.
                if (context.Download is { EngineReleased: true } && sourceFile.PlacementPath == sourceFile.RelativePath)
                    return new StageResult.Failed(
                        $"Cannot access the moved file: {sourceFile.RelativePath}. Check the catalog mount and retry.",
                        Retryable: true);

                return new StageResult.Failed(
                    $"Organized source file is missing on disk: {sourceFile.RelativePath}.", Retryable: false);
            }

            var alreadyProbed = await database.MediaSources.AnyAsync(
                source => source.MediaItemId == mediaItemId && source.Path == sourceFile.RelativePath, cancellationToken);
            if (alreadyProbed)
            {
                continue;
            }

            if (sourceFile.Kind == MediaSourceKind.Bluray)
            {
                if (context.Catalog.Type != CatalogType.Movie)
                    return new StageResult.Failed("BDMV is supported only in movie catalogs.", Retryable: false);
                BlurayPaths.ValidateStructure(absolute);
                database.MediaSources.Add(new MediaSource
                {
                    Id = Guid.NewGuid(), MediaItemId = mediaItemId, SourceFileId = sourceFile.Id,
                    Kind = MediaSourceKind.Bluray, Container = "bdmv", Path = sourceFile.RelativePath,
                    SizeBytes = sourceFile.SizeBytes, VersionName = sourceFile.Edition ?? "Blu-ray",
                    CreatedAt = DateTimeOffset.UtcNow,
                });
                continue;
            }
            var result = await probe.ProbeAsync(absolute, cancellationToken);
            var source = new MediaSource
            {
                Id = Guid.NewGuid(),
                MediaItemId = mediaItemId,
                SourceFileId = sourceFile.Id,
                VersionName = sourceFile.Edition,
                Container = result.Container,
                Path = sourceFile.RelativePath,
                SizeBytes = result.SizeBytes,
                Bitrate = result.Bitrate,
                DurationTicks = result.DurationTicks,
                ProbeSource = result.Source,
                CreatedAt = DateTimeOffset.UtcNow,
            };
            database.MediaSources.Add(source);

            foreach (var stream in result.Streams)
            {
                database.MediaStreams.Add(new MediaStream
                {
                    Id = Guid.NewGuid(),
                    MediaSourceId = source.Id,
                    StreamType = stream.Type,
                    Index = stream.Index,
                    Codec = stream.Codec,
                    Profile = stream.Profile,
                    Language = stream.Language,
                    Title = stream.Title,
                    Width = stream.Width,
                    Height = stream.Height,
                    FrameRate = stream.FrameRate,
                    BitDepth = stream.BitDepth,
                    HdrFormat = stream.HdrFormat,
                    DvProfile = stream.DolbyVision?.Profile,
                    DvLevel = stream.DolbyVision?.Level,
                    DvBlSignalCompatibilityId = stream.DolbyVision?.BlSignalCompatibilityId,
                    DvElPresent = stream.DolbyVision?.ElPresent,
                    Channels = stream.Channels,
                    SampleRate = stream.SampleRate,
                    Bitrate = stream.Bitrate,
                    IsDefault = stream.IsDefault,
                    IsForced = stream.IsForced,
                });
            }
        }

        await database.SaveChangesAsync(cancellationToken);
        return StageResult.Done;
    }
}

/// <summary>Fetches and caches metadata + images for the matched movies/series in all languages.</summary>
public sealed class EnrichStage(EnrichService enrichService, MediaServerDbContext database) : IPipelineStage
{
    public string Key => "enrich";
    public PipelinePhase Phase => PipelinePhase.Processing;
    public int Order => 600;
    public IngestStage Stage => IngestStage.Enrich;

    public bool ShouldRun(IngestContext context) => !context.Item.StagesCompleted.Contains(Key);

    public async Task<StageResult> RunAsync(IngestContext context, CancellationToken cancellationToken)
    {
        var graph = await IngestGraph.LoadAsync(database, context.Item.Id, cancellationToken);

        foreach (var item in graph.All.Where(item => item.Kind is MediaKind.Movie or MediaKind.Series or MediaKind.Episode))
        {
            await enrichService.EnrichAsync(context.Catalog, item, cancellationToken);
        }

        return StageResult.Done;
    }
}

/// <summary>Assigns the stable public id and makes the item browsable/playable.</summary>
public sealed class PublishStage(MediaServerDbContext database, WatchlistLibraryLinker watchlistLinker) : IPipelineStage
{
    public string Key => "publish";
    public PipelinePhase Phase => PipelinePhase.Processing;
    public int Order => 700;
    public IngestStage Stage => IngestStage.Publish;

    public bool ShouldRun(IngestContext context) => !context.Item.StagesCompleted.Contains(Key);

    public async Task<StageResult> RunAsync(IngestContext context, CancellationToken cancellationToken)
    {
        var graph = await IngestGraph.LoadAsync(database, context.Item.Id, cancellationToken);

        foreach (var item in graph.All)
        {
            item.PublicId ??= PublicIdFactory.ForItem(item);
            // Adoption normally clears this at identify; publishing is what makes it definitive — a
            // published item is not removed, whatever path it took here.
            item.RemovedAt = null;
            item.UpdatedAt = DateTimeOffset.UtcNow;
        }

        // Point the ingest item at the primary published media item (the movie, or the first episode).
        var primary = graph.Leaves.FirstOrDefault();
        if (primary is not null)
        {
            context.Item.MediaItemId = primary.Id;
        }

        await database.SaveChangesAsync(cancellationToken);

        // A freshly published identity may satisfy a wishlist title — reconcile the tracked titles so the
        // watchlist flips to "in library" as part of the publish, not a day later.
        await watchlistLinker.ReconcileAsync(cancellationToken);
        return StageResult.Done;
    }
}
