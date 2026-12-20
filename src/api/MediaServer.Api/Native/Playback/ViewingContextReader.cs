using MediaServer.Api.Catalogs;
using MediaServer.Api.Configuration;
using MediaServer.Api.Data;
using MediaServer.Api.Remux;
using Microsoft.EntityFrameworkCore;

namespace MediaServer.Api.Native.Playback;

internal sealed record ViewingSource(string Label, string Text);
internal sealed record ViewingContext(string Title, int? Season, int? Episode, long PositionSeconds,
    IReadOnlyList<ViewingSource> Sources);

internal sealed class ViewingContextReader(
    MediaServerDbContext database, MediaServerSettings settings, ICatalogPathSandbox sandbox, RemuxIndexStore indexes)
{
    internal async Task<ViewingContext?> ReadAsync(int viewer, ViewingQuestion question, CancellationToken ct)
    {
        var source = await database.MediaSources.AsNoTracking()
            .Include(s => s.MediaItem).ThenInclude(i => i!.Catalog)
            .Include(s => s.Streams.Where(t => t.StreamType == StreamType.Subtitle))
            .SingleOrDefaultAsync(s => s.Id == question.MediaSourceId && s.MediaItemId == question.ItemId &&
                s.MediaItem!.PublicId != null && s.MediaItem.RemovedAt == null, ct);
        if (source?.MediaItem is not { Kind: MediaKind.Movie or MediaKind.Episode } item ||
            (source.DurationTicks > 0 && question.PositionTicks > source.DurationTicks))
            return null;

        var title = item.Title;
        var evidence = new List<ViewingSource>();
        var seconds = question.PositionTicks / TimeSpan.TicksPerSecond;
        if (item.Kind == MediaKind.Episode)
        {
            // Episode titles and full synopses can reveal the ending on their own.
            var seriesTitle = await database.MediaItems.AsNoTracking()
                .Where(s => s.Id == item.SeriesId && s.Kind == MediaKind.Series && s.PublicId != null && s.RemovedAt == null)
                .Select(s => s.Title).SingleOrDefaultAsync(ct);
            if (seriesTitle is null || !await database.MediaItems.AnyAsync(s => s.Id == item.SeasonId &&
                    s.SeriesId == item.SeriesId && s.Kind == MediaKind.Season && s.PublicId != null && s.RemovedAt == null, ct))
                return null;
            title = seriesTitle;
            if (item.ParentIndexNumber is > 0 && item.IndexNumber is > 0)
                evidence.AddRange(await EarlierEpisodesAsync(viewer, item, question, ct));
        }

        ct.ThrowIfCancellationRequested();
        var scene = Dialogue(source, question);
        if (scene.Length > 0)
            evidence.Add(new ViewingSource(TimeSpan.FromSeconds(seconds).ToString(@"hh\:mm\:ss"), scene));

        return new ViewingContext(Clip(title, 200), item.ParentIndexNumber, item.IndexNumber, seconds, evidence);
    }

    private async Task<IEnumerable<ViewingSource>> EarlierEpisodesAsync(
        int viewer, MediaItem current, ViewingQuestion question, CancellationToken ct)
    {
        // Filter before ranking or sending any text. A rewatch, a skipped episode, a special
        // and a double episode overlapping this one all need more than a Played flag.
        var candidates = await (
            from episode in database.MediaItems.AsNoTracking()
            join state in database.UserItemData on episode.Id equals state.MediaItemId
            join parent in database.MediaItems on episode.SeasonId equals parent.Id
            where state.AppUserId == viewer && state.Played &&
                episode.Kind == MediaKind.Episode && episode.SeriesId == current.SeriesId &&
                episode.PublicId != null && episode.RemovedAt == null &&
                parent.Kind == MediaKind.Season && parent.SeriesId == current.SeriesId &&
                parent.PublicId != null && parent.RemovedAt == null &&
                episode.ParentIndexNumber > 0 && episode.IndexNumber > 0 &&
                (episode.ParentIndexNumber < current.ParentIndexNumber ||
                    (episode.ParentIndexNumber == current.ParentIndexNumber &&
                     episode.IndexNumber < current.IndexNumber &&
                     (episode.IndexNumberEnd ?? episode.IndexNumber) < current.IndexNumber))
            orderby episode.ParentIndexNumber descending, episode.IndexNumber descending
            select new
            {
                Season = episode.ParentIndexNumber,
                Number = episode.IndexNumber,
                Overview = database.MetadataRecords
                    .Where(m => m.MediaItemId == episode.Id && m.Overview != null && m.Overview.Trim() != "")
                    .OrderByDescending(m => m.Language == settings.PreferredLanguage)
                    .ThenBy(m => m.Language)
                    .Select(m => m.Overview).FirstOrDefault()
            }).Take(300).ToListAsync(ct);

        // Give older matches a chance even on a long-running series. Recency breaks ties.
        var terms = (question.Question + " " + question.PreviousQuestion)
            .Split([' ', '.', ',', '?', '!', '…', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Where(word => word.Length >= 4).Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToArray();
        return candidates.Where(e => !string.IsNullOrWhiteSpace(e.Overview))
            .OrderByDescending(e => terms.Count(term => e.Overview!.Contains(term, StringComparison.OrdinalIgnoreCase)))
            .Take(48).OrderBy(e => e.Season).ThenBy(e => e.Number)
            .Select(e => new ViewingSource($"S{e.Season:00}E{e.Number:00}", Clip(e.Overview!, 600)));
    }

    private string Dialogue(MediaSource source, ViewingQuestion question)
    {
        if (source.MediaItem?.Catalog is not { } catalog) return "";
        MatroskaIndex? index = null;
        var triedIndex = false;
        foreach (var track in source.Streams.OrderByDescending(s => s.Id == question.SubtitleStreamId)
                     .ThenBy(s => s.IsForced).ThenByDescending(s => s.IsDefault).ThenBy(s => s.Index))
        {
            if (track.IsExternal && track.ExternalPath is { } path && SubtitleFile.IsConvertible(path) &&
                sandbox.TryResolve(catalog, path, out var textPath))
            {
                var text = Recent(SubtitleFile.Read(textPath), 1_000_000, question.PositionTicks);
                if (text.Length != 0) return text;
            }
            else if (!track.IsExternal)
            {
                if (!triedIndex)
                {
                    triedIndex = true;
                    if (sandbox.TryResolve(catalog, source.Path, out var videoPath) && File.Exists(videoPath))
                        index = indexes.Load(source.Id, videoPath);
                }

                var embedded = index?.Tracks.FirstOrDefault(t =>
                    t.Kind == IndexedTrackKind.Subtitle && t.Ordinal == track.Index);
                if (embedded is { CueText: { } cues, SampleDurations: { } durations } &&
                    cues.Count == embedded.Samples.Count && durations.Count == cues.Count)
                {
                    var text = Recent(cues.Select((line, i) =>
                        new TextCue(embedded.Samples[i].Timestamp, durations[i], line)),
                        index!.TimestampScale, question.PositionTicks);
                    if (text.Length != 0) return text;
                }
            }
        }
        return "";
    }

    // MKV timestamps are in TimestampScale nanoseconds, sidecars use milliseconds.
    // Require the whole cue to have ended, including when a rewind lands in the middle.
    internal static string Recent(IEnumerable<TextCue> cues, long scale, long ticks)
    {
        if (scale <= 0) return "";
        var end = (decimal)ticks * 100 / scale;
        var start = end - 90_000_000_000m / scale;
        return string.Join("\n", cues.Where(c => c.Start >= 0 && c.Start >= start && c.Duration > 0 &&
                (decimal)c.Start + c.Duration <= end && !string.IsNullOrWhiteSpace(c.Text))
            .TakeLast(24).Select(c => Clip(c.Text, 160)));
    }

    private static string Clip(string value, int limit) => value.Length <= limit ? value : value[..limit];
}
