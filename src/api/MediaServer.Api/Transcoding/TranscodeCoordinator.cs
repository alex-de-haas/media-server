using System.Threading.Channels;
using MediaServer.Api.Data;
using MediaServer.Api.Library;
using Microsoft.EntityFrameworkCore;

namespace MediaServer.Api.Transcoding;

/// <summary>Persists engine transitions and promotes completed outputs into the library.</summary>
public sealed class TranscodeCoordinator(
    ITranscodeEngine engine,
    IServiceScopeFactory scopeFactory,
    ILogger<TranscodeCoordinator> logger,
    TimeProvider? clock = null)
    : BackgroundService
{
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(1500);
    private const int MaxAttempts = 5;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    // Events wake the same single reader as the periodic tick. Coalescing is safe because
    // the engine cache holds the latest snapshot. One reader also serializes allocation
    // of external stream indexes when two extractions target the same source.
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        engine.JobStarted += OnJobEvent;
        engine.JobCompleted += OnJobEvent;
        engine.JobFailed += OnJobEvent;
        try
        {
            using var timer = new PeriodicTimer(ProgressInterval);
            var tick = timer.WaitForNextTickAsync(stoppingToken).AsTask();
            var signal = _wake.Reader.ReadAsync(stoppingToken).AsTask();
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.WhenAny(tick, signal);
                if (tick.IsCompleted)
                {
                    if (!await tick) break;
                    tick = timer.WaitForNextTickAsync(stoppingToken).AsTask();
                }
                if (signal.IsCompleted)
                {
                    await signal;
                    signal = _wake.Reader.ReadAsync(stoppingToken).AsTask();
                }
                try { await ReconcileAsync(stoppingToken); }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Transcode reconciliation failed. Retrying on the next tick.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            engine.JobStarted -= OnJobEvent;
            engine.JobCompleted -= OnJobEvent;
            engine.JobFailed -= OnJobEvent;
        }
    }

    private void OnJobEvent(object? sender, string engineJobId) => _wake.Writer.TryWrite(true);

    internal async Task ReconcileAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<MediaServerDbContext>();
        var now = _clock.GetUtcNow();
        var active = await database.TranscodeJobs
            .Where(job => ((job.State == TranscodeJobState.Queued || job.State == TranscodeJobState.Running) &&
                (job.ImportDueAt == null || job.ImportDueAt <= now)) ||
                (job.Kind == TranscodeJobKind.Join || job.Kind == TranscodeJobKind.Bluray || job.OutputMountLabel != null) &&
                job.State == TranscodeJobState.Completed && !job.OutputImported)
            .ToListAsync(ct);

        var pending = new List<Guid>();
        var updates = new List<(TranscodeJob Job, JobSnapshot Snapshot)>();
        foreach (var job in active)
        {
            if (job.OutputMountLabel is not null)
            {
                await scope.ServiceProvider.GetRequiredService<TranscodeService>().ReconcileExportAsync(job,
                    scope.ServiceProvider.GetRequiredService<TranscodeOutputImporter>(), ct);
                continue;
            }
            if (job.Kind is TranscodeJobKind.Join or TranscodeJobKind.Bluray)
            {
                await scope.ServiceProvider.GetRequiredService<VideoPartJoinService>().ReconcileAsync(job, ct);
                continue;
            }
            if (job.ImportDueAt is not null) pending.Add(job.Id);
            else if (await engine.GetProgressAsync(job.EngineJobId, ct) is { } snapshot)
                updates.Add((job, snapshot));
        }

        if (updates.Count > 0)
        {
            // Read the engine outside the gate. Cancellation and removal may have committed
            // meanwhile, so check the database again before applying any buffered results.
            using var mutation = await LibraryFileMutation.EnterAsync(ct);
            var activeIds = await database.TranscodeJobs
                .Where(j => (j.State == TranscodeJobState.Queued || j.State == TranscodeJobState.Running)
                    && j.ImportDueAt == null)
                .Select(j => j.Id).ToHashSetAsync(ct);
            foreach (var (job, snapshot) in updates)
            {
                if (!activeIds.Contains(job.Id)) continue;
                Apply(job, snapshot);
                if (job.ImportDueAt is not null) pending.Add(job.Id);
            }
            await database.SaveChangesAsync(ct);
        }

        // A crash from here on needs only the local job and files, even if the engine evicts its snapshot.
        foreach (var id in pending) await PromoteAsync(id, ct);
    }

    private async Task PromoteAsync(Guid id, CancellationToken ct)
    {
        using var mutation = await LibraryFileMutation.EnterAsync(ct);
        using var scope = scopeFactory.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<MediaServerDbContext>();
        var job = await database.TranscodeJobs.SingleOrDefaultAsync(j => j.Id == id, ct);
        if (job is not { State: TranscodeJobState.Running, OutputImported: false, ImportDueAt: { } due } ||
            due > _clock.GetUtcNow()) return;

        try
        {
            var imported = job.Kind == TranscodeJobKind.Extract
                ? await scope.ServiceProvider.GetRequiredService<ExtractOutputImporter>().ImportAsync(job, ct, deferSave: true)
                : await scope.ServiceProvider.GetRequiredService<TranscodeOutputImporter>().ImportAsync(job, ct, deferSave: true);

            job.OutputImported = imported;
            job.State = imported ? TranscodeJobState.Completed : TranscodeJobState.Failed;
            job.ImportDueAt = null;
            job.CompletedAt = _clock.GetUtcNow();
            if (!imported) job.Error ??= "Transcode completed but the output file was missing.";
            // A single EF transaction records both the library rows (including partial extractions)
            // and their final disposition. No write transaction is held while probing files.
            await database.SaveChangesAsync(ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Discard any partially staged streams before writing the retry, and check for a
            // successful commit whose acknowledgment failed.
            database.ChangeTracker.Clear();
            var retry = await database.TranscodeJobs.SingleOrDefaultAsync(j => j.Id == id, ct);
            if (retry is not { State: TranscodeJobState.Running, OutputImported: false, ImportDueAt: not null }) return;
            retry.ImportFailures++;
            if (retry.ImportFailures >= MaxAttempts)
            {
                retry.State = TranscodeJobState.Failed;
                retry.CompletedAt = _clock.GetUtcNow();
                retry.ImportDueAt = null;
                retry.Error = $"Could not import the transcode output after {MaxAttempts} attempts.";
            }
            else
            {
                retry.ImportDueAt = _clock.GetUtcNow().AddSeconds(5 << (retry.ImportFailures - 1));
            }
            logger.LogError(exception, "Import attempt {Attempt} failed for transcode job {JobId}.", retry.ImportFailures, id);
            await database.SaveChangesAsync(ct);
        }
    }

    private void Apply(TranscodeJob job, JobSnapshot snapshot)
    {
        job.PercentComplete = snapshot.Complete ? 100 : snapshot.PercentComplete;
        switch (snapshot.State)
        {
            case "Running":
                job.State = TranscodeJobState.Running;
                break;
            case "Completed":
                // Keep the reservation and the public active state until promotion commits.
                job.State = TranscodeJobState.Running;
                job.ImportDueAt = _clock.GetUtcNow();
                break;
            case "Cancelled":
            case "Failed":
                job.State = snapshot.State == "Failed" ? TranscodeJobState.Failed : TranscodeJobState.Cancelled;
                job.CompletedAt ??= _clock.GetUtcNow();
                if (job.State == TranscodeJobState.Failed)
                    job.Error ??= snapshot.Error ?? "The transcode job failed.";
                break;
        }
    }
}
