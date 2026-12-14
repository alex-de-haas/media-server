using System.Text;
using MediaServer.Api.Catalogs;
using MediaServer.Api.Configuration;
using MediaServer.Api.Data;
using MediaServer.Api.Library;
using MediaServer.Api.Native.Playback;
using MediaServer.Api.Organizer;
using MediaServer.Api.Probe;
using Microsoft.EntityFrameworkCore;

namespace MediaServer.Api.Transcoding;

/// <summary>
/// Operator-facing transcode commands: create (resolve a movie's or an episode's source → engine job +
/// persisted row), list, cancel, remove. Delegates the actual encode to the external transcode-engine app;
/// persists only durable facts and state transitions — live progress stays in the engine.
/// </summary>
public sealed partial class TranscodeService(
    MediaServerDbContext database,
    ITranscodeEngine engine,
    ICatalogPathSandbox sandbox,
    MediaServerSettings settings,
    LibraryMoveGuard moveGuard,
    ILogger<TranscodeService> logger,
    TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public async Task<TranscodeJobResponse> CreateAsync(CreateTranscodeRequest request, CancellationToken cancellationToken)
    {
        // Serialize name admission with other library writers until the job owns its output path.
        using var mutation = await LibraryFileMutation.EnterAsync(cancellationToken);
        var versionName = NormalizeVersionName(request.VersionName);
        var source = await database.MediaSources
            .Include(candidate => candidate.MediaItem)
            .ThenInclude(item => item!.Catalog)
            .Include(candidate => candidate.Streams)
            .FirstOrDefaultAsync(candidate => candidate.Id == request.SourceId, cancellationToken)
            ?? throw new TranscodeRequestException("Media source not found.");

        var item = source.MediaItem ?? throw new TranscodeRequestException("Source is not attached to a media item.");
        TranscodeTargets.RequireMovieOrEpisode(item, "can be converted");

        // The mirror of the move coordinator's transcode check: a move is relocating this title's files (an
        // episode's move is its series'), so an encode reading them (and writing a sibling into the old
        // catalog) would break both.
        if (await moveGuard.IsItemMovingAsync(item.Id, cancellationToken))
        {
            throw new TranscodeConflictException(LibraryMoveGuard.MoveInProgressError);
        }

        var catalog = item.Catalog ?? throw new TranscodeRequestException("Source's catalog is unavailable.");
        var jobId = Guid.NewGuid();
        var exportLabel = request.OutputMountLabel;
        TranscodeTooling? tooling = null;
        if (exportLabel is null) CatalogAccess.RequireWritable(catalog);
        else if (!(tooling = await engine.GetToolingAsync(cancellationToken)).IdempotentTranscodes)
            throw new TranscodeRequestException("Update Transcode Engine to 0.14.0 or newer to use recoverable exports.");

        var mergeStreams = await ResolveMergeStreamsAsync(request, source, cancellationToken);
        var selectedVideo = ResolveVideoSelection(request, source, mergeStreams);
        if (selectedVideo is not null && !(tooling ??= await engine.GetToolingAsync(cancellationToken)).ExplicitVideoSelection)
            throw new TranscodeRequestException("Update Transcode Engine to use explicit video selection and video track names.");

        var isMerge = request.MergeStreamIds is { Count: > 0 };
        var codec = ResolveCodec(request, isMerge);
        var hardware = NormalizeHardware(request.HardwareAcceleration);
        var encoderQuality = request.EncoderQuality;
        if (encoderQuality is { } value)
        {
            if (string.IsNullOrWhiteSpace(request.VideoCodec) || codec == "copy" || hardware == "auto")
                throw new TranscodeRequestException("Choose a video codec and a specific encoder to use a native quality value.");
            if (!string.IsNullOrWhiteSpace(request.QualityLevel))
                throw new TranscodeRequestException("Choose either a native encoder quality value or a quality preset.");
            tooling ??= await engine.GetToolingAsync(cancellationToken);
            if (EncoderQualityError(value, codec, hardware, tooling, out var canonicalQuality) is { } error)
                throw new TranscodeRequestException(error);
            encoderQuality = canonicalQuality;
        }
        var qualityLevel = codec == "copy" || encoderQuality is not null ? null : NormalizeQualityLevel(request.QualityLevel);
        var dolbyVision = ResolveDolbyVision(request, codec, source.Streams);

        // Resolve track selection and target resolution against the source's probed streams.
        var orderedAudio = source.Streams.Where(stream => !stream.IsExternal && stream.StreamType == StreamType.Audio)
            .OrderBy(stream => stream.Index).Select(stream => stream.Index).ToList();
        var orderedSubtitles = source.Streams.Where(stream => !stream.IsExternal && stream.StreamType == StreamType.Subtitle)
            .OrderBy(stream => stream.Index).Select(stream => stream.Index).ToList();

        var audioSelection = ResolveSelection(request.AudioStreamIndexes, orderedAudio, "audio");
        var subtitleSelection = ResolveSelection(request.SubtitleStreamIndexes, orderedSubtitles, "subtitle");
        var defaultAudio = ResolveDefault(request.DefaultAudioStreamIndex, ref audioSelection, orderedAudio, "audio");
        var defaultSubtitle = ResolveDefault(request.DefaultSubtitleStreamIndex, ref subtitleSelection, orderedSubtitles, "subtitle");

        // Downscale only — never upscale, and never when remuxing (copy keeps the original picture untouched).
        // Max known video height (ignores a null/cover-art stream that might sort first); null only when no
        // video height is known at all, in which case we don't scale rather than risk an upscale.
        var sourceHeight = selectedVideo is not null ? selectedVideo.Height : source.Streams.Where(stream => !stream.IsExternal && stream.StreamType == StreamType.Video)
            .Max(stream => stream.Height);
        int? targetHeight = null;
        if (codec != "copy" && request.MaxHeight is { } requestedHeight)
        {
            if (requestedHeight is < 16 or > 4320)
            {
                throw new TranscodeRequestException("maxHeight must be between 16 and 4320.");
            }

            // Downscale only: apply the target solely when the real source height is known and strictly larger.
            if (sourceHeight is { } known && requestedHeight < known)
            {
                targetHeight = requestedHeight;
            }
        }

        if (!sandbox.TryResolve(catalog, source.Path, out var inputAbsolute) || !File.Exists(inputAbsolute))
        {
            throw new TranscodeRequestException("Source file not found on disk.");
        }

        // Resolved here rather than with the other engine arguments below, because what a job re-encodes is
        // part of what separates its output from another's.
        var audioTargets = ResolveAudioTargets(request, source, audioSelection);

        var outputRelative = versionName is not null
            ? await NamedOutputRelativeAsync(catalog, item, source.Path, versionName, cancellationToken)
            : BuildOutputRelative(
                source.Path,
                VersionLabel(codec, targetHeight, isMerge, qualityLevel, audioTargets?.Select(target => target.Codec).ToList(),
                    dolbyVision is not null, encoderQuality is { } nativeQuality ? FormatEncoderQuality(hardware, nativeQuality) : null));
        string outputAbsolute;
        if (exportLabel is not null)
        {
            var export = new TranscodeExports(settings).Resolve(jobId, exportLabel, Path.GetFileName(outputRelative));
            outputRelative = export.Relative;
            outputAbsolute = export.Absolute;
        }
        else if (!sandbox.TryResolve(catalog, outputRelative, out outputAbsolute))
        {
            throw new TranscodeRequestException("Could not place the output inside the catalog.");
        }

        // Names and paths held by versions or active jobs cannot be reused. Explicitly named outputs also
        // protect untracked files; legacy automatic naming retains its orphan-output retry behavior.
        var existingVersions = await database.MediaSources.AsNoTracking()
            .Where(candidate => candidate.MediaItem!.CatalogId == catalog.Id &&
                (candidate.MediaItemId == item.Id || EF.Functions.Collate(candidate.Path, "NOCASE") == outputRelative))
            .Select(candidate => new { candidate.MediaItemId, candidate.Path, candidate.VersionName })
            .ToListAsync(cancellationToken);
        if (exportLabel is null && existingVersions.Any(candidate =>
                string.Equals(candidate.Path, outputRelative, StringComparison.OrdinalIgnoreCase) ||
                (versionName is not null && candidate.MediaItemId == item.Id &&
                    string.Equals(candidate.VersionName, versionName, StringComparison.OrdinalIgnoreCase))))
        {
            throw new TranscodeVersionNameException("A version with this name already exists. Choose another name.");
        }

        var activeJobs = await database.TranscodeJobs.AsNoTracking()
            .Where(candidate => candidate.CatalogId == catalog.Id && candidate.OutputMountLabel == exportLabel &&
                (candidate.State == TranscodeJobState.Queued || candidate.State == TranscodeJobState.Running))
            .Select(candidate => new { candidate.MediaItemId, candidate.OutputPath, candidate.VersionName })
            .ToListAsync(cancellationToken);
        if (exportLabel is null && activeJobs.Any(candidate =>
                string.Equals(candidate.OutputPath, outputRelative, StringComparison.OrdinalIgnoreCase) ||
                (versionName is not null && candidate.MediaItemId == item.Id &&
                    string.Equals(candidate.VersionName, versionName, StringComparison.OrdinalIgnoreCase))))
        {
            throw new TranscodeVersionNameException("A version with this name is already being created. Choose another name.");
        }
        if (versionName is not null && (File.Exists(outputAbsolute) || Directory.Exists(outputAbsolute)))
            throw new TranscodeVersionNameException("A file with this version name already exists. Choose another name.");

        var input = ToMount(inputAbsolute)
            ?? throw new TranscodeRequestException("The catalog root is not bound as a media mount; transcoding needs the same host path bound into the transcode-engine.");
        var output = exportLabel is not null ? (Label: exportLabel, Relative: outputRelative) :
            ToMount(outputAbsolute) ?? throw new TranscodeRequestException("The output path is not under a configured media mount.");

        var additionalInputs = ResolveMergeInputs(mergeStreams, catalog);
        var metadataOverrides = ResolveMetadataOverrides(request, source, mergeStreams);

        var job = new TranscodeJob
        {
            Id = jobId,
            OutputMountLabel = exportLabel,
            EngineJobId = jobId.ToString("N"),
            MediaSourceId = source.Id,
            MediaItemId = item.Id,
            CatalogId = catalog.Id,
            Name = Path.GetFileName(outputRelative),
            VersionName = versionName,
            InputPath = source.Path,
            OutputPath = outputRelative,
            VideoCodec = codec,
            HardwareAcceleration = hardware,
            QualityLevel = qualityLevel,
            EncoderQuality = encoderQuality,
            ReEncodedAudioTracks = audioTargets?.Count ?? 0,
            DolbyVision = dolbyVision,
            State = TranscodeJobState.Queued,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        var engineRequest = new TranscodeJobRequest(
            input.Label, input.Relative, output.Label, output.Relative, codec, hardware, qualityLevel,
            targetHeight, audioSelection, subtitleSelection, defaultAudio, defaultSubtitle,
            additionalInputs, metadataOverrides, audioTargets,
            DolbyVision: dolbyVision, VideoStreamIndex: request.VideoStreamIndex, ClientJobId: exportLabel is null ? null : jobId,
            EncoderQuality: encoderQuality);
        if (exportLabel is not null)
        {
            job.ExportSubmissionJson = System.Text.Json.JsonSerializer.Serialize(engineRequest);
            database.TranscodeJobs.Add(job);
            await database.SaveChangesAsync(cancellationToken);
            await SubmitExportAsync(job, cancellationToken);
            return TranscodeJobResponse.From(job, engine.GetSnapshot(job.EngineJobId));
        }
        JobDescriptor descriptor;
        try { descriptor = await engine.CreateAsync(engineRequest, cancellationToken); }
        catch (InvalidOperationException exception) { throw new TranscodeRequestException(exception.Message); }

        job.EngineJobId = descriptor.JobId;
        if (exportLabel is null) database.TranscodeJobs.Add(job);
        await database.SaveChangesAsync(cancellationToken);

        logger.LogInformation("Created transcode job {JobId} for source {SourceId} → {Output}.", descriptor.JobId, source.Id, outputRelative);
        return TranscodeJobResponse.From(job, engine.GetSnapshot(descriptor.JobId));
    }

    public async Task<IReadOnlyList<TranscodeJobResponse>> ListAsync(CancellationToken cancellationToken)
    {
        var jobs = await database.TranscodeJobs
            .AsNoTracking()
            // An extraction's files are the only record of what it produces — it has no single OutputPath —
            // so without them a listed extraction would report having made nothing.
            .Include(job => job.Outputs)
            .OrderByDescending(job => job.CreatedAt)
            .ToListAsync(cancellationToken);

        return jobs.Select(job => TranscodeJobResponse.From(job, engine.GetSnapshot(job.EngineJobId))).ToList();
    }

    public IReadOnlyList<string> OutputDestinations => new TranscodeExports(settings).Destinations;

    public async Task<string?> ExportFileAsync(Guid id, CancellationToken cancellationToken)
    {
        var job = await database.TranscodeJobs.AsNoTracking().FirstOrDefaultAsync(job => job.Id == id, cancellationToken);
        if (job is null || job.State != TranscodeJobState.Completed || !job.OutputImported || job.OutputMountLabel is null) return null;
        var path = new TranscodeExports(settings).Resolve(job);
        return File.Exists(path) ? path : null;
    }

    public async Task<bool> CancelAsync(Guid id, CancellationToken cancellationToken)
    {
        TranscodeJob? job;
        using (await LibraryFileMutation.EnterAsync(cancellationToken))
        {
            job = await database.TranscodeJobs.FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);
            if (job is null)
            {
                return false;
            }

            if (job.ImportDueAt is not null)
                throw new LibraryFileBusyException("The engine has finished. Wait for the library import to complete.");
            if (job.OutputMountLabel is not null)
            {
                job.CancellationRequested = true;
                await database.SaveChangesAsync(cancellationToken);
                return true; // Reconcile confirms the same job before cancelling an uncertain submission.
            }
            if ((job.Kind == TranscodeJobKind.Join || job.Kind == TranscodeJobKind.Bluray))
            {
                job.CancellationRequested = true;
                await database.SaveChangesAsync(cancellationToken);
            }
        }
        await engine.CancelAsync(job.EngineJobId, cancellationToken);
        if ((job.Kind == TranscodeJobKind.Join || job.Kind == TranscodeJobKind.Bluray)) return true;

        // The engine response can arrive after the coordinator scheduled or committed an import.
        // Use the same gate as reconciliation, but never hold it across the network call.
        using var mutation = await LibraryFileMutation.EnterAsync(cancellationToken);
        await database.Entry(job).ReloadAsync(cancellationToken);
        if (database.Entry(job).State == EntityState.Detached) return false;
        if (job.ImportDueAt is not null)
            throw new LibraryFileBusyException("The engine has finished. Wait for the library import to complete.");
        if (job.State is TranscodeJobState.Queued or TranscodeJobState.Running)
        {
            job.State = TranscodeJobState.Cancelled;
            job.CompletedAt = DateTimeOffset.UtcNow;
            await database.SaveChangesAsync(cancellationToken);
        }

        return true;
    }

    public async Task<bool> RemoveAsync(Guid id, bool deleteOutput, CancellationToken cancellationToken)
    {
        string engineJobId;
        using (await LibraryFileMutation.EnterAsync(cancellationToken))
        {
            var job = await database.TranscodeJobs.FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);
            if (job is null)
            {
                return false;
            }

            if (job.ImportDueAt is not null)
                throw new LibraryFileBusyException("Wait for the library import to complete before removing this job.");
            if (job.OutputMountLabel is not null)
            {
                if (job.State is TranscodeJobState.Queued or TranscodeJobState.Running)
                    throw new LibraryFileBusyException();
                // Keep ownership in the database until cleanup succeeds, including after engine restarts.
                await engine.RemoveAsync(job.EngineJobId, deleteOutput: false, cancellationToken);
                if (deleteOutput) new TranscodeExports(settings).Delete(job);
                database.TranscodeJobs.Remove(job);
                await database.SaveChangesAsync(cancellationToken);
                return true;
            }
            if ((job.Kind == TranscodeJobKind.Join || job.Kind == TranscodeJobKind.Bluray) &&
                (job.State is TranscodeJobState.Queued or TranscodeJobState.Running ||
                 job.State == TranscodeJobState.Completed && !job.OutputImported))
                throw new LibraryFileBusyException();
            // Imported versions are removed through the library, not through job history.
            if ((job.Kind == TranscodeJobKind.Join || job.Kind == TranscodeJobKind.Bluray) && job.OutputImported) deleteOutput = false;
            engineJobId = job.EngineJobId;
            database.TranscodeJobs.Remove(job);
            await database.SaveChangesAsync(cancellationToken);
        }
        // Best-effort engine/file cleanup AFTER the row is gone, so a transient engine failure can't roll
        // back (or block) the removal the operator asked for.
        try
        {
            await engine.RemoveAsync(engineJobId, deleteOutput, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Removed transcode job {JobId} but the engine cleanup failed.", id);
        }

        return true;
    }

    private static string? NormalizeVersionName(string? name)
    {
        if (name is null) return null;
        if (!LibrarySourceService.TryNormalizeEdition(name, out var normalized, out var error))
            throw new TranscodeVersionNameException(error);
        if (normalized is null) throw new TranscodeVersionNameException("Enter a version name.");
        if (normalized.Length > 120) throw new TranscodeVersionNameException("Use no more than 120 characters for the version name.");
        return normalized;
    }

    private async Task<string> NamedOutputRelativeAsync(Catalog catalog, MediaItem item, string inputPath, string name, CancellationToken ct)
    {
        string canonical;
        if (item.Kind == MediaKind.Episode)
        {
            var series = await database.MediaItems.AsNoTracking().FirstOrDefaultAsync(candidate => candidate.Id == item.SeriesId, ct)
                ?? throw new TranscodeRequestException("The episode's series is unavailable.");
            canonical = LibraryNaming.ForEpisode(series, item, ".mkv", name);
        }
        else canonical = LibraryNaming.ForMovie(catalog, item, ".mkv", name);
        var fileName = Path.GetFileName(canonical);
        // Keep the complete UTF-8 filename within the common 255-byte component limit, including
        // the engine's hidden .{stem}.{32-character job ID}.part.mkv output (39 extra ASCII bytes).
        if (Encoding.UTF8.GetByteCount(fileName) > 255 - 39)
            throw new TranscodeVersionNameException("The resulting filename is too long. Use a shorter version name.");
        // Keep the physical folder, but do not accumulate the input version's suffix in the new name.
        var directory = Path.GetDirectoryName(inputPath.Replace('\\', '/'))?.Replace('\\', '/');
        return string.IsNullOrEmpty(directory) ? fileName : $"{directory}/{fileName}";
    }

    /// <summary>Output is a sibling of the input with a descriptive version suffix (codec + resolution, or
    /// "Remux"), always in a Matroska (.mkv) container — the universal carrier that keeps every audio track,
    /// subtitle, attachment and HDR layer. The suffix captures the codec and target resolution; conversions
    /// that share those but differ only in track selection still land on the same path, which the caller's
    /// existing "a version already lives here" check rejects. Operates on the catalog-root-relative (posix)
    /// path.</summary>
    internal static string BuildOutputRelative(string sourceRelative, string label)
    {
        var slashed = sourceRelative.Replace('\\', '/');
        var lastSlash = slashed.LastIndexOf('/');
        var directory = lastSlash >= 0 ? slashed[..lastSlash] : string.Empty;
        var file = lastSlash >= 0 ? slashed[(lastSlash + 1)..] : slashed;

        var dot = file.LastIndexOf('.');
        var stem = dot >= 0 ? file[..dot] : file;

        var name = $"{stem} - {label}.mkv";
        return directory.Length > 0 ? $"{directory}/{name}" : name;
    }

    /// <summary>Validates the fixed grid selection against this source before any engine call.</summary>
    internal static MediaStream? ResolveVideoSelection(CreateTranscodeRequest request, MediaSource source, IReadOnlyList<MediaStream> mergeStreams)
    {
        if (request.VideoStreamIndex is not { } index) return null;
        var video = source.Streams.FirstOrDefault(s => !s.IsExternal && s.StreamType == StreamType.Video && s.Index == index)
            ?? throw new TranscodeRequestException("The selected video stream does not belong to this container.");
        // Some muxers expose unflagged cover art as ordinary video. Match playback's picture rule,
        // while retaining containers whose only video uses an image codec (for example MJPEG).
        if (NativePlaybackResolver.StillImages.Contains(video.Codec ?? string.Empty)
            && source.Streams.Any(s => !s.IsExternal && s.StreamType == StreamType.Video
                && !NativePlaybackResolver.StillImages.Contains(s.Codec ?? string.Empty)))
            throw new TranscodeRequestException("The selected video track is cover art. Select the film's video track.");
        if (request.AudioStreamIndexes is null || request.SubtitleStreamIndexes is null)
            throw new TranscodeRequestException("Explicit video selection requires explicit audio and subtitle selections.");
        if (request.AudioStreamIndexes.Count == 0 && !mergeStreams.Any(s => s.StreamType == StreamType.Audio))
            throw new TranscodeRequestException("Select at least one audio track.");
        return video;
    }

    /// <summary>
    /// What happens to the video, and the refusal of the knobs that then make no sense.
    /// <para>
    /// Merging says what joins the output, not what happens to the picture, so a merge may re-encode too —
    /// shrinking a remux while folding its dubs in is one pass over the file rather than two, and the second
    /// pass would re-encode what the first had just written. What a merge keeps is the <b>default</b>: with
    /// no <c>videoCodec</c> at all the video is copied, where a plain job encodes to HEVC. Re-encoding is the
    /// expensive and lossy direction, and it must never be what omission buys.
    /// </para>
    /// <para>
    /// The engine enforces the same rule. This mirrors it so a contradictory combination fails here, with a
    /// message naming the app's own vocabulary, rather than coming back as a rejected job.
    /// </para>
    /// </summary>
    internal static string ResolveCodec(CreateTranscodeRequest request, bool isMerge)
    {
        var unstated = string.IsNullOrWhiteSpace(request.VideoCodec);
        var codec = isMerge && unstated ? "copy" : NormalizeCodec(request.VideoCodec);
        if (codec == "copy" && (request.MaxHeight is not null || request.QualityLevel is not null))
        {
            throw new TranscodeRequestException(isMerge && unstated
                ? "maxHeight and qualityLevel need a videoCodec — a merge that names none copies the video."
                : "maxHeight and qualityLevel cannot be set when the video is copied.");
        }

        return codec;
    }

    /// <summary>The one value <c>dolbyVision</c> takes besides <c>keep</c>, as the engine spells it.</summary>
    public const string DolbyVisionToProfile81 = "toProfile81";

    /// <summary>What a converted version's label carries: the profile it was rewritten to.</summary>
    public const string DolbyVisionLabel = "DV 8.1";

    /// <summary>
    /// Resolves the request's <c>dolbyVision</c>: null (keep, the default) or <see cref="DolbyVisionToProfile81"/>.
    /// The conversion rides on a video copy — a re-encode drops Dolby Vision whatever is asked — and only a
    /// dual-layer profile 7 has anything to rewrite: a profile 8 is already what it produces, a profile 5 has
    /// no HDR10 base layer, and a version whose record is not yet recorded is refused with the step that
    /// records it, rather than sent to an engine that would refuse it three stages in. Mirrors the engine's
    /// own rules so a contradictory request fails here, in this app's vocabulary.
    /// </summary>
    internal static string? ResolveDolbyVision(CreateTranscodeRequest request, string codec, IEnumerable<MediaStream> streams)
    {
        switch (request.DolbyVision?.Trim().ToLowerInvariant())
        {
            case null or "" or "keep":
                return null;
            case "toprofile81":
                break;
            default:
                throw new TranscodeRequestException($"dolbyVision '{request.DolbyVision}' is not supported (use 'keep' or 'toProfile81').");
        }

        if (codec != "copy")
        {
            throw new TranscodeRequestException(
                "Converting Dolby Vision to profile 8.1 keeps the picture as it is: a re-encode drops Dolby Vision whatever is asked. Choose “Keep original video”.");
        }

        // The picture, by the rule every other surface uses: the first video stream by index that is not a
        // still image, which is how a cover a muxer wrote as a video track is passed over.
        var video = NativePlaybackResolver.PictureFor(streams.Where(stream => !stream.IsExternal &&
            (request.VideoStreamIndex is null || stream.Index == request.VideoStreamIndex)));
        if (video is null)
        {
            throw new TranscodeRequestException("This version has no video stream to convert.");
        }

        if (video.DvProfile is not { } profile)
        {
            throw new TranscodeRequestException(video.HdrFormat?.Contains("Dolby Vision", StringComparison.OrdinalIgnoreCase) == true
                ? "This version's Dolby Vision profile is not recorded yet. Refresh the catalog's media data, then convert."
                : "This version's video is not Dolby Vision, so there is nothing to convert.");
        }

        if (profile != 7)
        {
            throw new TranscodeRequestException(
                $"This version's video is Dolby Vision profile {profile}, not the dual-layer profile 7 this conversion rewrites.");
        }

        return DolbyVisionToProfile81;
    }

    /// <summary>
    /// The version label used for the output filename: "Remux" for a plain video copy, otherwise the codec
    /// plus the target height when downscaling (e.g. "HEVC 1080p") or just the codec at full resolution.
    /// A merge appends "Merged" — on its own for the copy it used to always be, after the encode label when
    /// it is both.
    /// <para>
    /// The label is not decoration: it is the whole of what distinguishes one output path from another, and
    /// the duplicate check refuses a second job producing a path that already exists. Folding the encode
    /// into "Merged" would make "merge these dubs" and "merge these dubs into a 1080p HEVC" collide.
    /// </para>
    /// </summary>
    internal static string VersionLabel(
        string codec,
        int? targetHeight,
        bool isMerge = false,
        string? qualityLevel = null,
        IReadOnlyCollection<string>? audioCodecs = null,
        bool dolbyVision = false,
        string? encoderQualityLabel = null)
    {
        var parts = new List<string>(4);

        // A merged copy stays plain "Merged": that is the name every merge has produced so far, and a
        // "Remux Merged" would be a new path for the identical job.
        if (!isMerge || codec != "copy")
        {
            parts.Add(codec == "copy"
                ? "Remux"
                : targetHeight is { } height ? $"{CodecLabel(codec)} {height}p" : CodecLabel(codec));
        }

        // Two jobs differing only by quality must not collide. The default is left out: it never varies, and
        // adding a word to every existing path would rename versions that are already on disk.
        if (encoderQualityLabel is not null)
        {
            // q:v is the FFmpeg option name, but a colon cannot go in an output filename.
            parts.Add(encoderQualityLabel.Replace(':', '-'));
        }
        else if (codec != "copy" && qualityLevel is not null && qualityLevel != DefaultQualityLevel)
        {
            parts.Add($"{char.ToUpperInvariant(qualityLevel[0])}{qualityLevel[1..]}");
        }

        // Re-encoded audio changes what comes out as surely as the picture settings do — and on a video copy
        // it is the *only* thing that changes, so "shrink the dubs, keep every frame" would otherwise land on
        // the path a plain remux already holds and be refused as a duplicate. Named only when there is one,
        // for the same reason the default level is: every path on disk today was produced with audio copied.
        if (AudioLabel(audioCodecs) is { } audio)
        {
            parts.Add(audio);
        }

        // A rewritten Dolby Vision is a different file from a plain copy of the same source, so the two must
        // not land on one path; named after the audio, before "Merged", like the other things a copy changes.
        if (dolbyVision)
        {
            parts.Add(DolbyVisionLabel);
        }

        if (isMerge)
        {
            parts.Add("Merged");
        }

        return string.Join(" ", parts);
    }

    /// <summary>The codecs a job re-encodes audio to, as one uppercase token — "EAC3", or "AC3+EAC3" for a
    /// request naming both. Null when every track is copied, which is the case the label stays silent about.
    /// Sorted so the token depends on what a job does, not on the order the tracks were listed in.</summary>
    private static string? AudioLabel(IReadOnlyCollection<string>? audioCodecs) =>
        audioCodecs is { Count: > 0 }
            ? string.Join("+", audioCodecs
                .Select(codec => codec.ToUpperInvariant())
                .Distinct()
                .OrderBy(codec => codec, StringComparer.Ordinal))
            : null;

    private static string CodecLabel(string codec) => codec == "h264" ? "H.264" : "HEVC";

    /// <summary>Validates a requested per-type stream selection against the source's streams. Null = copy all
    /// (left to the engine's default). An explicit list must reference real streams of that type; order is
    /// preserved and duplicates dropped. An empty list drops every stream of that type.</summary>
    private static IReadOnlyList<int>? ResolveSelection(IReadOnlyList<int>? requested, IReadOnlyList<int> available, string kind)
    {
        if (requested is null)
        {
            return null;
        }

        var valid = available.ToHashSet();
        var result = new List<int>();
        foreach (var index in requested)
        {
            if (!valid.Contains(index))
            {
                throw new TranscodeRequestException($"Stream {index} is not a {kind} track of this source.");
            }

            if (!result.Contains(index))
            {
                result.Add(index);
            }
        }

        return result;
    }

    /// <summary>Resolves the chosen default track. A non-null choice forces an explicit selection (so the
    /// engine can translate the absolute index into an output position) and must be one of the copied tracks.</summary>
    private static int? ResolveDefault(int? requested, ref IReadOnlyList<int>? selection, IReadOnlyList<int> available, string kind)
    {
        if (requested is not { } index)
        {
            return null;
        }

        selection ??= available;
        if (!selection.Contains(index))
        {
            throw new TranscodeRequestException($"The default {kind} track must be one of the copied {kind} tracks.");
        }

        return index;
    }

    /// <summary>Maps an absolute path under a configured catalog mount to that mount's <c>Label</c> plus a
    /// path relative to the mount root, so the engine resolves it against its own media root with the same
    /// label (the same host path). Returns null when no mount contains the path. Mirrors the same mapping
    /// the torrent client does for save directories.</summary>
    /// <summary>The sidecar streams this job merges in, in a stable order — their position here is the
    /// engine input ordinal each becomes.</summary>
    private async Task<IReadOnlyList<MediaStream>> ResolveMergeStreamsAsync(
        CreateTranscodeRequest request, MediaSource source, CancellationToken cancellationToken)
    {
        if (request.MergeStreamIds is not { Count: > 0 } ids)
        {
            return [];
        }

        var streams = await database.MediaStreams
            .Where(stream => stream.MediaSource!.MediaItemId == source.MediaItemId && stream.IsExternal &&
                (stream.StreamType == StreamType.Audio || stream.StreamType == StreamType.Subtitle) && ids.Contains(stream.Id))
            .OrderBy(stream => stream.Index)
            .ThenBy(stream => stream.Id)
            .ToListAsync(cancellationToken);

        if (streams.Count != ids.Distinct().Count())
        {
            throw new TranscodeRequestException("One or more of the selected tracks is not an external audio or subtitle file of this title.");
        }

        return streams;
    }

    /// <summary>
    /// Turns the sidecar streams into engine inputs. The engine appends each file's tracks to the output;
    /// the sidecars themselves are not consumed, because the merge writes a new version alongside them and
    /// removing one stays a separate, deliberate act.
    /// </summary>
    private IReadOnlyList<EngineAdditionalInput>? ResolveMergeInputs(IReadOnlyList<MediaStream> streams, Catalog catalog)
    {
        if (streams.Count == 0)
        {
            return null;
        }

        var inputs = new List<EngineAdditionalInput>(streams.Count);
        foreach (var stream in streams)
        {
            if (stream.ExternalPath is not { Length: > 0 } relative)
            {
                throw new TranscodeRequestException("A selected track has no file to merge from.");
            }

            if (!sandbox.TryResolve(catalog, relative, out var absolute) || !File.Exists(absolute))
            {
                throw new TranscodeRequestException($"The file for '{Path.GetFileName(relative)}' is missing on disk.");
            }

            var mount = ToMount(absolute)
                ?? throw new TranscodeRequestException("A selected track is not under a configured media mount.");

            // The sidecar holds one track of its own kind, so index 0 is it.
            inputs.Add(stream.StreamType == StreamType.Subtitle
                ? new EngineAdditionalInput(mount.Label, mount.Relative, null, [0])
                : new EngineAdditionalInput(mount.Label, mount.Relative, [0], null));
        }

        return inputs;
    }

    /// <summary>
    /// Maps each requested edit onto the stream it names. An embedded stream is addressed within the primary
    /// input by its own index; a sidecar being merged becomes its own input, where it is the only track and
    /// therefore index 0. An edit naming a sidecar that is not part of this merge has no output stream to
    /// write to and is refused rather than silently dropped.
    /// <para>
    /// A language is normalized onto the library's vocabulary and <b>refused when unrecognized</b>. This is
    /// the one place a language is typed rather than read out of a file, and the value is written into the
    /// output permanently: a track tagged <c>ru</c> or <c>rsu</c> is one no "play my language" control will
    /// ever find, and re-encoding gigabytes is a bad way to learn it.
    /// </para>
    /// </summary>
    internal static IReadOnlyList<EngineMetadataOverride>? ResolveMetadataOverrides(
        CreateTranscodeRequest request, MediaSource source, IReadOnlyList<MediaStream> mergeStreams)
    {
        if (request.MetadataEdits is not { Count: > 0 } edits)
        {
            return null;
        }

        var overrides = new List<EngineMetadataOverride>(edits.Count);
        foreach (var edit in edits)
        {
            if (edit.Language is null && edit.Title is null)
            {
                throw new TranscodeRequestException("A track edit must set a language or a title.");
            }

            var language = edit.Language;
            if (language is not null)
            {
                language = LanguageTags.Normalize(language)
                    ?? throw new TranscodeRequestException(
                        $"'{edit.Language}' is not a language code this library knows. Use an ISO 639-2 tag (e.g. 'rus', 'eng').");
            }

            var mergeOrdinal = mergeStreams.ToList().FindIndex(stream => stream.Id == edit.StreamId);
            if (mergeOrdinal >= 0)
            {
                overrides.Add(new EngineMetadataOverride(mergeOrdinal + 1, 0, language, edit.Title));
                continue;
            }

            var embedded = source.Streams.FirstOrDefault(stream => stream.Id == edit.StreamId && !stream.IsExternal)
                ?? throw new TranscodeRequestException(
                    "A track edit names a track that is neither in this version nor among the tracks being merged.");

            var included = embedded.StreamType switch
            {
                StreamType.Video => request.VideoStreamIndex == embedded.Index,
                StreamType.Audio => request.AudioStreamIndexes?.Contains(embedded.Index) ?? true,
                StreamType.Subtitle => request.SubtitleStreamIndexes?.Contains(embedded.Index) ?? true,
                _ => false,
            };
            if (!included) throw new TranscodeRequestException("A track edit must name a selected track; video names require explicit video selection.");
            overrides.Add(new EngineMetadataOverride(0, embedded.Index, language, edit.Title));
        }

        return overrides;
    }

    /// <summary>
    /// Turns the request's per-track audio targets into the engine's (input, streamIndex) form. Only the
    /// version's own embedded tracks can be re-encoded: a sidecar being merged in arrives as its own input
    /// whose single stream the engine addresses by ordinal, and re-encoding a dub while folding it in is a
    /// combination nothing has asked for — better refused than half-supported.
    /// </summary>
    internal static IReadOnlyList<EngineAudioTarget>? ResolveAudioTargets(
        CreateTranscodeRequest request, MediaSource source, IReadOnlyList<int>? audioSelection)
    {
        if (request.AudioTargets is not { Count: > 0 } targets)
        {
            return null;
        }

        var resolved = new List<EngineAudioTarget>(targets.Count);
        var seen = new HashSet<Guid>();
        foreach (var target in targets)
        {
            var codec = NormalizeAudioCodec(target.Codec);
            if (target.Bitrate is not null and (< 32 or > 1536))
            {
                throw new TranscodeRequestException("An audio bitrate must be between 32 and 1536 kbps.");
            }

            if (!seen.Add(target.StreamId))
            {
                throw new TranscodeRequestException("A track cannot be given two audio targets.");
            }

            var stream = source.Streams.FirstOrDefault(entry =>
                entry.Id == target.StreamId && !entry.IsExternal && entry.StreamType == StreamType.Audio)
                ?? throw new TranscodeRequestException(
                    "An audio target names a track that is not an audio track of this version.");

            // Dropping a track and re-encoding it are contradictory instructions, and the engine can only
            // attach -c:a:N to a position it maps.
            if (audioSelection?.Contains(stream.Index) == false)
            {
                throw new TranscodeRequestException(
                    "An audio target names a track this job is dropping.");
            }

            resolved.Add(new EngineAudioTarget(0, stream.Index, codec, target.Bitrate));
        }

        return resolved;
    }

    private (string? Label, string Relative)? ToMount(string absolutePath) =>
        CatalogMounts.TryResolve(settings, absolutePath, out var label, out var relative)
            ? (label, relative)
            : null;

    private static string NormalizeCodec(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        null or "" or "hevc" or "h265" or "x265" => "hevc",
        "h264" or "avc" or "x264" => "h264",
        "copy" or "remux" => "copy",
        _ => throw new TranscodeRequestException($"videoCodec '{raw}' is not supported (use 'h264', 'hevc' or 'copy')."),
    };

    /// <summary>The default level is the measured point where the software and hardware encoders come out
    /// equal, so omitting it behaves the same whichever encoder the host reaches.</summary>
    internal const string DefaultQualityLevel = "high";

    private static string? EncoderQualityError(
        double value, string codec, string hardware, TranscodeTooling tooling, out double canonicalQuality)
    {
        canonicalQuality = value;
        if (tooling.EncoderQualityOptions is not { } options)
            return "Update Transcode Engine to use a native encoder quality value.";
        var option = options.FirstOrDefault(option => option.VideoCodec == codec && option.HardwareAcceleration == hardware);
        if (option is null)
            return "The selected encoder is unavailable for this video codec.";
        if (!double.IsFinite(value) || value < option.Min || value > option.Max)
            return FormattableString.Invariant($"The selected encoder's {option.Parameter} value must be between {option.Min} and {option.Max}.");
        if (option.Step == 1 && value != Math.Truncate(value))
            return $"The selected encoder's {option.Parameter} value must be a whole number.";
        if (option.Step == 0.01)
        {
            // Ignore binary floating-point noise and persist the value that the encoder applies.
            canonicalQuality = Math.Round(value, 2);
            if (Math.Abs(value - canonicalQuality) > 1e-9)
                return $"The selected encoder's {option.Parameter} value accepts up to two decimal places.";
        }
        return null;
    }

    internal static string FormatEncoderQuality(string hardware, double value)
    {
        var label = hardware switch
        {
            "none" => "CRF",
            "vaapi" => "VAAPI QP",
            "amf" => "AMF QP",
            "videotoolbox" => "VideoToolbox q:v",
            _ => throw new ArgumentOutOfRangeException(nameof(hardware)),
        };
        return FormattableString.Invariant($"{label} {value}");
    }

    private static string NormalizeQualityLevel(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        null or "" => DefaultQualityLevel,
        "highest" => "highest",
        "high" => "high",
        "balanced" => "balanced",
        "small" => "small",
        _ => throw new TranscodeRequestException(
            $"qualityLevel '{raw}' is not supported (use 'highest', 'high', 'balanced' or 'small')."),
    };

    private static string NormalizeAudioCodec(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        null or "" or "eac3" or "e-ac-3" or "ddp" => "eac3",
        "ac3" or "ac-3" => "ac3",
        _ => throw new TranscodeRequestException($"Audio codec '{raw}' is not supported (use 'eac3')."),
    };

    private static string NormalizeHardware(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        null or "" or "auto" => "auto",
        "vaapi" => "vaapi",
        "amf" => "amf",
        "videotoolbox" => "videotoolbox",
        "none" or "software" or "cpu" => "none",
        _ => throw new TranscodeRequestException($"hardwareAcceleration '{raw}' is not supported (use 'auto', 'none', 'vaapi', 'amf' or 'videotoolbox')."),
    };
}
