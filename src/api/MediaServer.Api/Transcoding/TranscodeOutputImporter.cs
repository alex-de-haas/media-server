using MediaServer.Api.Catalogs;
using MediaServer.Api.Data;
using MediaServer.Api.Probe;
using Microsoft.EntityFrameworkCore;

namespace MediaServer.Api.Transcoding;

/// <summary>
/// Turns a completed transcode output into a new <see cref="MediaSource"/> version of the same title:
/// probes the output file and attaches a source (+ streams) to the original's media item, so the smaller
/// re-encode appears in the client's version picker for the operator to verify before deleting the original.
/// Mirrors how <see cref="Pipeline.Stages.ProbeStage"/> builds sources, but for one already-known item — no
/// re-identify, so the output can never be mistaken for a new title. The source carries no
/// <see cref="MediaSource.SourceFileId"/> (it is not produced by an ingest/scan).
/// </summary>
public sealed class TranscodeOutputImporter(
    MediaServerDbContext database,
    ICatalogPathSandbox sandbox,
    IMediaProbe probe,
    ILogger<TranscodeOutputImporter> logger,
    MediaServer.Api.Configuration.MediaServerSettings? settings = null)
{
    /// <summary>Probes the job's output and attaches it as a new version of the job's item. Returns false when the
    /// output file is missing on disk (the caller should mark the job failed). Idempotent: a second call for
    /// the same output is a no-op.</summary>
    public async Task<bool> ImportAsync(TranscodeJob job, CancellationToken cancellationToken, bool deferSave = false)
    {
        if (job.OutputMountLabel is not null)
        {
            var path = new TranscodeExports(settings ?? new()).Resolve(job);
            if (!File.Exists(path)) return false;
            var exported = await probe.ProbeAsync(path, cancellationToken);
            if (exported.DurationTicks <= 0 || exported.SizeBytes <= 0) return false;
            job.OutputImported = true;
            await database.SaveChangesAsync(cancellationToken);
            return true;
        }
        var catalog = await database.Catalogs.FirstOrDefaultAsync(candidate => candidate.Id == job.CatalogId, cancellationToken);
        if (catalog is null)
        {
            logger.LogWarning("Transcode job {JobId}: catalog {CatalogId} not found; cannot import output.", job.Id, job.CatalogId);
            return false;
        }

        // Only a conversion composes a single output; the coordinator routes an extraction elsewhere, and a
        // job that reached here with nothing to import is a bug rather than a missing file.
        if (job.OutputPath is not { Length: > 0 } outputPath)
        {
            logger.LogWarning("Transcode job {JobId} has no composed output to import.", job.Id);
            return false;
        }

        if (!sandbox.TryResolve(catalog, outputPath, out var absolute) || !File.Exists(absolute))
        {
            logger.LogWarning("Transcode job {JobId}: output '{Output}' is missing on disk.", job.Id, outputPath);
            return false;
        }

        // The completion can be observed twice (the engine event and the reconcile tick, or across a restart);
        // dedup on (item, path) so the version is created exactly once.
        var alreadyImported = await database.MediaSources.AnyAsync(
            source => source.MediaItemId == job.MediaItemId && source.Path == job.OutputPath, cancellationToken);
        if (alreadyImported)
        {
            return true;
        }

        if ((job.Kind == TranscodeJobKind.Join || job.Kind == TranscodeJobKind.Bluray) && job.ExpectedDurationSeconds is not > 0)
            throw new IOException("The join duration is not confirmed yet; retrying before import.");
        var result = await probe.ProbeAsync(absolute, cancellationToken);
        if ((job.Kind == TranscodeJobKind.Join || job.Kind == TranscodeJobKind.Bluray) && (result.DurationTicks <= 0 ||
            (job.ExpectedDurationSeconds is { } expected && Math.Abs(result.DurationTicks / (double)TimeSpan.TicksPerSecond - expected) > 0.5)))
        {
            job.Error = "The joined output has an unexpected duration; it was not added to the library.";
            return false;
        }
        var source = new MediaSource
        {
            // A retry of a library conversion must have the same database identity.
            Id = job.Kind == TranscodeJobKind.Convert ? job.Id : Guid.NewGuid(),
            MediaItemId = job.MediaItemId,
            SourceFileId = null,
            VersionName = VersionLabel(job, result),
            Container = result.Container,
            Path = job.OutputPath,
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

        // The coordinator saves ordinary conversions in the same commit as their job status.
        if (deferSave) return true;
        try { await database.SaveChangesAsync(cancellationToken); }
        catch
        {
            // A failed insert must not leak pending source/stream rows into a later coordinator save.
            foreach (var entry in database.ChangeTracker.Entries<MediaStream>()
                .Where(entry => entry.Entity.MediaSourceId == source.Id).ToList())
                entry.State = EntityState.Detached;
            database.Entry(source).State = EntityState.Detached;
            throw;
        }
        logger.LogInformation(
            "Transcode job {JobId}: imported output as a new '{Version}' version of item {ItemId}.",
            job.Id, source.VersionName, job.MediaItemId);
        return true;
    }

    /// <summary>Names the imported version from what the output actually contains: "Remux" (with the kept
    /// resolution) for a video copy, otherwise the real video codec plus its height (e.g. "HEVC 1080p"). Read
    /// from the probe so the label always reflects the produced file, not just the requested settings.</summary>
    private static string VersionLabel(TranscodeJob job, ProbeResult result)
    {
        if (job.VersionName is { } versionName) return versionName;
        if (job.Kind == TranscodeJobKind.Bluray) return job.Name ?? "Blu-ray MKV";
        if (job.Kind == TranscodeJobKind.Join)
        {
            // Recover the reserved edition from the durable path, including after a restart.
            // Jobs created before readable filenames keep their original generic label.
            var match = System.Text.RegularExpressions.Regex.Match(
                Path.GetFileNameWithoutExtension(job.OutputPath) ?? string.Empty, @" - (Joined(?: [1-9][0-9]*)?)$");
            return match.Success ? match.Groups[1].Value : "Joined";
        }
        var video = result.Streams.FirstOrDefault(stream => stream.Type == StreamType.Video);
        var height = video?.Height;

        if (string.Equals(job.VideoCodec, "copy", StringComparison.OrdinalIgnoreCase))
        {
            var remux = height is { } remuxHeight ? $"Remux {remuxHeight}p" : "Remux";
            // The output's own record says profile 8 — but so does a plain copy of a profile 8 source, so the
            // conversion is named from what the job did rather than from what the file now is.
            return string.Equals(job.DolbyVision, TranscodeService.DolbyVisionToProfile81, StringComparison.OrdinalIgnoreCase)
                ? $"{remux} {TranscodeService.DolbyVisionLabel}"
                : remux;
        }

        var codec = string.Equals(video?.Codec, "h264", StringComparison.OrdinalIgnoreCase) ? "H.264" : "HEVC";
        var label = height is { } encodeHeight ? $"{codec} {encodeHeight}p" : codec;
        return job.EncoderQuality is { } quality
            ? $"{label} {TranscodeService.FormatEncoderQuality(job.HardwareAcceleration, quality)}"
            : label;
    }
}
