using MediaServer.Api.Configuration;
using MediaServer.Api.Data;
using MediaServer.Api.IO;
using MediaServer.Api.Pipeline;
using MediaServer.Api.Realtime;
using Microsoft.EntityFrameworkCore;

namespace MediaServer.Api.Torrents;

/// <summary>
/// Bridges the (database-unaware) torrent engine to persistence and the pipeline. Broadcasts live
/// progress on a timer, and translates engine events into persisted <see cref="DownloadState"/>
/// transitions that re-drive the affected ingest item. On startup it re-adds non-terminal downloads
/// so they resume after a restart.
/// </summary>
public sealed class TorrentCoordinator(
    ITorrentEngine engine,
    IServiceScopeFactory scopeFactory,
    IRealtimeNotifier notifier,
    ILogger<TorrentCoordinator> logger)
    : BackgroundService
{
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(1500);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        engine.MetadataReceived += OnMetadataReceived;
        engine.DownloadCompleted += OnDownloadCompleted;
        engine.DownloadErrored += OnDownloadErrored;
        engine.VpnStatusChanged += OnVpnStatusChanged;
        engine.DhtStatusChanged += OnDhtStatusChanged;

        await ResumeDownloadsAsync(stoppingToken);

        try
        {
            using var timer = new PeriodicTimer(ProgressInterval);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await BroadcastProgressAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        finally
        {
            engine.MetadataReceived -= OnMetadataReceived;
            engine.DownloadCompleted -= OnDownloadCompleted;
            engine.DownloadErrored -= OnDownloadErrored;
            engine.VpnStatusChanged -= OnVpnStatusChanged;
            engine.DhtStatusChanged -= OnDhtStatusChanged;
        }
    }

    private async Task ResumeDownloadsAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<MediaServerDbContext>();

            var active = await database.Downloads.AsNoTracking()
                .Where(download => !download.StopRequested && !download.EngineReleased && (download.State == DownloadState.Downloading
                                   || download.State == DownloadState.Queued
                                   || download.State == DownloadState.Seeding))
                .Select(download => download.Id).ToListAsync(cancellationToken);

            foreach (var id in active)
            {
                using var gate = await IngestMutationGate.EnterAsync(id, cancellationToken);
                var download = await database.Downloads.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
                if (download is null || download.SourceUri is null || download.StopRequested || download.EngineReleased ||
                    download.State is not (DownloadState.Downloading or DownloadState.Queued or DownloadState.Seeding)) continue;
                try
                {
                    var source = ResolveResumeSource(download.SourceUri!);
                    if (source is null)
                    {
                        logger.LogWarning("Cannot resume download {InfoHash}: source {SourceUri} is unavailable.", download.InfoHash, download.SourceUri);
                        continue;
                    }

                    await engine.AddAsync(source, download.SavePath, autoStart: true, cancellationToken);
                }
                catch (Exception exception)
                {
                    logger.LogWarning(exception, "Failed to resume download {InfoHash} after restart.", download.InfoHash);
                }
            }
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Error resuming downloads after restart.");
        }
    }

    /// <summary>Rebuilds the torrent source from the persisted handle: a magnet URI, or a stored
    /// .torrent file. Returns null when the stored file is missing.</summary>
    private static TorrentSource? ResolveResumeSource(string sourceUri)
    {
        if (sourceUri.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
        {
            return new TorrentSource.Magnet(sourceUri);
        }

        return File.Exists(sourceUri) ? new TorrentSource.File(File.ReadAllBytes(sourceUri), Path.GetFileName(sourceUri)) : null;
    }

    private async Task BroadcastProgressAsync(CancellationToken cancellationToken)
    {
        var snapshots = engine.GetAllSnapshots();
        if (snapshots.Count == 0)
        {
            return;
        }

        using var scope = scopeFactory.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<MediaServerDbContext>();
        var byHash = await database.Downloads
            .AsNoTracking()
            .ToDictionaryAsync(download => download.InfoHash, download => download, StringComparer.OrdinalIgnoreCase, cancellationToken);

        foreach (var snapshot in snapshots)
        {
            if (!byHash.TryGetValue(snapshot.InfoHash, out var download))
            {
                continue;
            }

            // Prefer the engine's own ETA (it derives it from real piece completion); fall back to a local
            // estimate for older engine builds that don't send one.
            long? eta = snapshot.EtaSeconds
                ?? (snapshot.DownloadRateBytesPerSecond > 0 && !snapshot.Complete
                    ? (long)(snapshot.SizeBytes * (1 - snapshot.PercentComplete / 100.0) / snapshot.DownloadRateBytesPerSecond)
                    : null);

            // Send the live engine state (e.g. Paused/Downloading), not the persisted DownloadState — the
            // UI derives the pause/resume affordance from it, and the DB state never reflects a pause. Coarse
            // DB transitions ride the separate downloadStateChanged event.
            await notifier.DownloadProgressAsync(new DownloadProgress(
                download.Id,
                snapshot.EngineState,
                snapshot.PercentComplete,
                snapshot.DownloadRateBytesPerSecond,
                snapshot.UploadRateBytesPerSecond,
                snapshot.Ratio,
                snapshot.Peers,
                snapshot.SizeBytes,
                eta,
                snapshot.Seeds,
                snapshot.Leeches,
                snapshot.AvailablePeers,
                snapshot.DownloadedBytes,
                snapshot.UploadedBytes,
                snapshot.RemainingBytes,
                snapshot.TotalPieces,
                snapshot.CompletePieces), cancellationToken);

            // Self-heal a missed completion: the engine reports the torrent complete but our persisted
            // state never caught up (e.g. a re-added, already-complete torrent that finished hashing). Drive
            // the completion transition now — idempotent, and only while the state is still non-terminal.
            if (snapshot.Complete && download.State is DownloadState.Queued or DownloadState.Downloading)
            {
                await HandleCompletedAsync(snapshot.InfoHash);
            }
        }
    }

    private void OnMetadataReceived(object? sender, string infoHash) => RunSafely(() => HandleMetadataAsync(infoHash));

    private void OnDownloadCompleted(object? sender, string infoHash) => RunSafely(() => HandleCompletedAsync(infoHash));

    private void OnDownloadErrored(object? sender, string infoHash) => RunSafely(() => HandleErroredAsync(infoHash));

    // VPN status is engine-wide (one tunnel for all downloads); forward it straight to the realtime
    // stream — no persistence, the UI shows it as a live indicator.
    private void OnVpnStatusChanged(object? sender, VpnStatus status) =>
        RunSafely(() => notifier.VpnStatusChangedAsync(new VpnStatusChanged(
            status.Connected, status.TunnelInterface, status.TunnelAddress, status.ExitIp, status.ExitCountry, status.CheckedAt,
            status.Profile, status.PendingProfile, status.LastError)));

    // DHT health is engine-wide too, and equally not persisted — it is a live indicator only.
    private void OnDhtStatusChanged(object? sender, DhtStatus status) =>
        RunSafely(() => notifier.DhtStatusChangedAsync(new DhtStatusChanged(
            status.Enabled, status.Running, status.State, status.NodeCount)));

    private async Task HandleMetadataAsync(string infoHash)
    {
        using var scope = scopeFactory.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<MediaServerDbContext>();
        var id = await database.Downloads.AsNoTracking().Where(x => x.InfoHash == infoHash).Select(x => (Guid?)x.Id).FirstOrDefaultAsync();
        if (id is null) return;
        using var gate = await IngestMutationGate.EnterAsync(id.Value, CancellationToken.None);
        var fileService = scope.ServiceProvider.GetRequiredService<DownloadFileService>();
        var filesystem = scope.ServiceProvider.GetRequiredService<IFilesystemInspector>();
        var pipelineQueue = scope.ServiceProvider.GetRequiredService<IPipelineQueue>();

        var download = await database.Downloads
            .Include(item => item.Catalog)
            .FirstOrDefaultAsync(item => item.Id == id.Value);
        if (download is null || download.StopRequested || download.EngineReleased)
        {
            return;
        }

        var files = engine.GetFiles(infoHash);
        var snapshot = engine.GetSnapshot(infoHash);
        if (snapshot?.Name is { Length: > 0 } && string.IsNullOrEmpty(download.Name))
        {
            download.Name = snapshot.Name;
            await database.SaveChangesAsync();
        }

        await fileService.UpsertSourceFilesAsync(download.Id, files, CancellationToken.None);
        if (await BlockSeriesDiscAsync(database, download, files)) return;

        // Magnet free-space check: size is only known now. Cannot refuse retroactively, so warn.
        if (snapshot is { SizeBytes: > 0 } && download.Catalog is { } catalog &&
            snapshot.SizeBytes > filesystem.GetAvailableFreeBytes(catalog.Root))
        {
            logger.LogWarning("Download {InfoHash} ({Size} bytes) may not fit in catalog '{Catalog}'.",
                infoHash, snapshot.SizeBytes, catalog.Name);
        }

        await EnqueueIngestAsync(database, pipelineQueue, download.Id);
    }

    internal async Task HandleCompletedAsync(string infoHash)
    {
        using var scope = scopeFactory.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<MediaServerDbContext>();
        var id = await database.Downloads.AsNoTracking().Where(x => x.InfoHash == infoHash).Select(x => (Guid?)x.Id).FirstOrDefaultAsync();
        if (id is null) return;
        using var gate = await IngestMutationGate.EnterAsync(id.Value, CancellationToken.None);
        var fileService = scope.ServiceProvider.GetRequiredService<DownloadFileService>();
        var pipelineQueue = scope.ServiceProvider.GetRequiredService<IPipelineQueue>();

        var download = await database.Downloads.FirstOrDefaultAsync(item => item.Id == id.Value);
        if (download is null || download.StopRequested || download.EngineReleased)
        {
            return;
        }

        // A timer tick or event may refer to a removed registration. Recheck under the
        // download gate and use files only while the same complete snapshot is current.
        // If a fresh frame raced this read, the next progress tick retries it.
        if (download.State is DownloadState.Completed or DownloadState.Seeding or DownloadState.StoppedSeeding) return;
        if (engine.GetSnapshot(infoHash) is not { Complete: true } completed) return;
        var files = engine.GetFiles(infoHash);
        if (files.Count == 0 || engine.GetSnapshot(infoHash) != completed) return;
        await fileService.UpsertSourceFilesAsync(download.Id, files, CancellationToken.None);
        if (await BlockSeriesDiscAsync(database, download, files)) return;

        // Organize owns the acknowledged stop/remove barrier before moving files.
        download.State = download.KeepSeeding ? DownloadState.Seeding : DownloadState.Completed;
        download.CompletedAt = DateTimeOffset.UtcNow;
        download.RetainedBytes = completed.SizeBytes;
        await database.SaveChangesAsync();

        await notifier.DownloadStateChangedAsync(new DownloadStateChanged(download.Id, download.State.ToString(), download.Name));
        await EnqueueIngestAsync(database, pipelineQueue, download.Id);
    }

    private async Task<bool> BlockSeriesDiscAsync(MediaServerDbContext database, Download download, IReadOnlyList<TorrentFileInfo> files)
    {
        if (!files.Any(f => Bluray.BlurayPaths.RootOfMember(f.RelativePath) is not null)) return false;
        var type = await database.Catalogs.Where(c => c.Id == download.CatalogId).Select(c => c.Type).SingleAsync();
        if (type == CatalogType.Movie) return false;
        download.State = DownloadState.Error;
        var items = await database.IngestItems.Where(i => i.DownloadId == download.Id).ToListAsync();
        foreach (var item in items)
        {
            item.Status = IngestStatus.Failed;
            item.LastError = "BDMV is supported only in movie catalogs. Downloaded data has been retained.";
        }
        await database.SaveChangesAsync();
        await engine.StopAsync(download.InfoHash, CancellationToken.None);
        await notifier.DownloadStateChangedAsync(new DownloadStateChanged(download.Id, download.State.ToString(), download.Name));
        return true;
    }

    private async Task HandleErroredAsync(string infoHash)
    {
        using var scope = scopeFactory.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<MediaServerDbContext>();
        var id = await database.Downloads.AsNoTracking().Where(x => x.InfoHash == infoHash).Select(x => (Guid?)x.Id).FirstOrDefaultAsync();
        if (id is null) return;
        using var gate = await IngestMutationGate.EnterAsync(id.Value, CancellationToken.None);
        var pipelineQueue = scope.ServiceProvider.GetRequiredService<IPipelineQueue>();

        var download = await database.Downloads.FirstOrDefaultAsync(item => item.Id == id.Value);
        if (download is null || download.StopRequested || download.EngineReleased)
        {
            return;
        }

        download.State = DownloadState.Error;
        await database.SaveChangesAsync();
        await notifier.DownloadStateChangedAsync(new DownloadStateChanged(download.Id, download.State.ToString(), download.Name));
        await EnqueueIngestAsync(database, pipelineQueue, download.Id);
    }

    private static async Task EnqueueIngestAsync(MediaServerDbContext database, IPipelineQueue pipelineQueue, Guid downloadId)
    {
        var ingestIds = await database.IngestItems
            .Where(item => item.DownloadId == downloadId)
            .Select(item => item.Id)
            .ToListAsync();

        foreach (var id in ingestIds)
        {
            pipelineQueue.Enqueue(id);
        }
    }

    private void RunSafely(Func<Task> work)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await work();
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Torrent coordinator event handler failed.");
            }
        });
    }
}
