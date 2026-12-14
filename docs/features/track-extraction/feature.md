---
created: 2026-08-07
updated: 2026-12-14
summary: Write a version's embedded audio and subtitle tracks out as files beside it, recorded as external streams.
---

# Track Extraction

A version's embedded audio and subtitle tracks can be written out as files beside
it, each recorded as an external `MediaStream` of the same source. A movie's version
or an episode's: the file lands beside whichever video it came out of, in the season
folder for an episode ([episode-media](../episode-media/feature.md)). A series extra's
is refused by name, since nothing displays an extra.

This is the exact inverse of merging, and it lands on the model that already
exists: an extracted track **is** a sidecar, indistinguishable from one a release
shipped. Everything
[external-track-sidecars](../external-track-sidecars/feature.md) does — listing
them apart in the Media tab, removing one entry-or-file, merging a chosen set back
into a new version, filling in missing specs on the backfill, taking them along
when the video is deleted — applies to an extracted track with nothing written
for it.

## What it is for, stated honestly

The two kinds are not equally useful, and the surface says so rather than offering
one control that means two different things.

**A subtitle earns its file.** Clients read sidecar subtitles from disk, the naming
convention this app writes is the one they match on, and as a file a subtitle can
be retimed, corrected, or handed to something else. It also survives a remux that
drops the embedded track.

**An audio track does not become playable.** External audio is inert — Infuse
supports it by no route, and Jellyfin has no delivery for it either. Extracting a
dub is therefore an **archival** act: it is how a track is kept before the container
is rebuilt without it. That is a real workflow (a 141 GB remux in the development
library is 87.5 GB of audio), but it is a two-step one, and the grid marks separate audio as needing a merge for playback.

## The container is not touched

Extraction copies out; it never rewrites the video. Dropping a track from the
container stays what it already is — a conversion composed in the
[Convert dialog](../convert-dialog/feature.md).

So a track exists in **two places** afterwards, which is designed for rather than
discovered:

- **Re-extracting is refused, not duplicated.** An extracted row records the track
  it came out of (`MediaStream.SourceStreamIndex`), so "already out" is a property
  of the row. Removing the sidecar makes the track extractable again — an operator
  who deleted it is asking for exactly that.

  **The job history cannot answer this**, which is why the field exists. Dismissing
  a terminal job is an ordinary action and cascades its output rows away; a job
  whose import only partly succeeded ends up `Failed` with the sidecars it did
  produce still on disk. Either would let the guard forget a track was out and
  write a second copy under a different name — the naming rule avoids the
  collision, so nothing else would notice.
- **Merging an extracted sidecar back into its own version is left alone.** It
  would produce a container carrying that track twice, and nothing guards against
  it, because the Management grid already holds the controls to avoid it: the
  embedded track can be dropped in the same job that folds the sidecar in. A guard
  would refuse a combination the operator can already compose correctly.
- **Nothing in the UI says a sidecar was extracted.** The Media tab makes no
  distinction between one this app produced and one a release shipped — that would
  be a difference the sidecar model draws nowhere else, on every row, to annotate a
  case the operator created moments earlier. `SourceStreamIndex` exists only to
  refuse a second extraction and is never displayed.

## Formats

**Audio is always `.mka`.** Matroska carries the language and the title inside the
file, which is precisely the property the sidecar feature values it for — it is why
a `.mka` never needs its name to be authoritative, and why `AudioTrackLabeler`
exists only for the elementary streams (`.ac3`, `.eac3`, `.dts`, `.aac`) that have
nowhere to put one. Writing a raw elementary stream here would manufacture that
problem on purpose. The stream is copied byte for byte and the row's language and
title are written into the container as it is produced, so the file reads back
correctly on any later scan.

**Subtitles are text only, in their own format:**

| source codec | output | how |
| --- | --- | --- |
| `subrip` | `.srt` | copy |
| `ass`, `ssa` | `.ass` | copy |
| `webvtt` | `.vtt` | copy |
| `mov_text` | `.srt` | `-c:s srt` — text to text, the one conversion here |

**Nothing touches the character encoding, and that is a guarantee rather than an
omission.** An embedded text subtitle is already UTF-8 by its container's
specification — Matroska says so in the codec id itself (`S_TEXT/UTF8` *is*
`subrip`; `S_TEXT/ASS` and `S_TEXT/SSA` are specified the same way), and `mov_text`
is UTF-8 by the 3GPP timed-text spec. Converting from a legacy code page was the
muxer's job when the release was built, so a stream copy writes the same bytes back
out. It follows that **mojibake in an extracted file was already in the source** —
a release muxed under the wrong declared charset, visible during playback too — and
extraction reproduces it faithfully instead of guessing. A charset detector would
apply a heuristic to data that is correct by construction. No BOM is written
either: clients read BOM-less UTF-8, and a leading BOM breaks naive parsers on the
index line.

**Bitmap subtitles are not extracted** — `hdmv_pgs_subtitle`, `dvd_subtitle`,
`dvb_subtitle` and `xsub` are refused. They already reach the viewer by Direct Play
from the container, no client reads them better as a file, and VobSub needs an
`.idx`/`.sub` *pair*, which breaks the one-track-one-file assumption in both the
sidecar model and the engine's publish protocol. The grid disables extraction for such a row and explains why, rather than letting a composed job come back as a 400.

A subtitle whose codec the library does not know is refused too, naming the fix:
there is no telling what file it should become, and guessing would write an `.srt`
full of nothing.

## Naming

`SidecarNaming.For` is the rule, shared with ingest rather than re-implemented. It
is keyed on an opaque id — a `SourceFile` when ingest places a file a release
shipped, a `MediaStream` when a track is extracted — because the rule has no reason
to know which, and two copies would eventually disagree on the slug.

**The cohort includes the sidecars already on disk.** The slug exists to tell apart
companions of the same kind and language, and extracting a second Russian dub next
to an existing `Movie.rus.mka` is exactly that case — but the existing file is not
in the batch being named. Left out, `Unique` would quietly produce `Movie.rus.2.mka`
while the track's own group name sat unused, which is the failure the slug rule was
written to prevent. Nothing already on disk is renamed, so an existing lone track
keeps the plain form and only the newcomer carries a slug — asymmetric, and the only
option that does not rewrite files a client may already be reading.

**Names already taken on disk are reserved too**, not just the ones with rows. A
sidecar's entry can be dropped while its file is kept, and an operator can copy a
subtitle in by hand; either leaves a file the database knows nothing about. The
engine writes with ffmpeg's `-y`, which is right for a conversion (the operator
named that exact path) and wrong here, where the name is generated — it would
silently replace a retained or hand-edited subtitle. A reserved name says nothing
about crowding, because an unknown file has no language to compare: it only takes
its own name out of circulation.

Tracks are ordered by their position in the container, not by the order a client
listed them, so the naming rule's position fallback is stable.

**Index assignment goes through the same rule as ingest** — `ExternalStreamIndex`
starts at 1000 and continues past whatever the source already carries, so nothing
reuses an index a client may be selecting on. That rule is shared for the same
reason the naming is: the failure of two copies disagreeing would be a client
silently playing the wrong track.

## The job

Extraction runs in the [`transcode-engine`](https://github.com/alex-de-haas/transcode-engine/blob/main/docs/features/extract-jobs/feature.md)
app, which grew an `outputs` list for it: one ffmpeg invocation writes every
selected track, so a nineteen-dub remux is read once rather than nineteen times.
The `api` image ships without `ffmpeg` and keeps it that way.

The request leaves `videoCodec`, `hardwareAcceleration`, and the other picture
settings null. Even `videoCodec: "copy"` is invalid for extraction: the engine
refuses it because there is no video output. Stream copying is selected by the
individual output's null `codec`.

`TranscodeJob.Kind` tells the two shapes apart, and `TranscodeJobOutput` holds each
planned file. The names are fixed at submit time because the engine writes them, and
the language and title are carried rather than re-read: a `.srt` has nowhere to hold
them, so re-reading one would unlabel every extracted subtitle.

`TranscodeCoordinator` branches on the kind when a job completes. A conversion's
single output becomes a new version; an extraction's files become external streams
of the source it read, probed for their codec, channels and sample rate so a row
reads like any other track. Importing is idempotent on `(source, path)`, because a
completion is observed twice — the engine event and the reconcile tick, or across a
restart.

Ordinary conversions and extractions stay active until the library write succeeds.
The database stores the next import time and the failure count. A temporary
exception retries after 5, 10, 20 and 40 seconds. The fifth failure records an
error. After a restart a pending job needs no live engine to finish importing.
A successful import and the job's completion flag are saved together.
Cancel and remove requests return HTTP 409 while the library import is pending.
The coordinator and cancellation handler recheck job state after engine calls.
Once cancellation is saved, a late completion cannot schedule an import. Once an
import is recorded, a late cancellation cannot overwrite it.

The upgrade marks earlier completed jobs as imported when their version or all
their external tracks still match the recorded paths. It leaves other completed
jobs in history. A missing entry can mean the operator removed or renamed a
version or track, so the upgrade never reimports historical files automatically.

The shared engine event reader opens the subscription before the Transcode client
refreshes its job list. It delivers buffered events in order after the refresh.
It checks individual jobs directly after one minute without an update.
A delayed progress frame cannot replace a terminal snapshot.

**Promotions run one at a time.** The per-job dedup above keeps one job from being
promoted twice but says nothing about two *different* jobs, and an extraction picks
its external indexes by reading the rows already on the source. Two completions
racing on one source would both read the same rows, both allocate the same index,
and leave two external tracks a client cannot tell apart — there is no unique
constraint on `(MediaSourceId, Index)` to catch it. A single gate in the
coordinator serializes them; a promotion is a probe and a few inserts, so a lock
per source would need its own lifetime management to buy a concurrency nobody is
waiting on.

**A completed job missing an output fails while importing the rest**, naming what is
missing. Leaving a produced file with no row pointing at it is the one outcome the
sidecar model exists to prevent.

## In Management

Each embedded audio or supported text-subtitle row has an Extract action. Track
checkboxes enable batch extraction from the action row beneath the table header.
The container chevron reveals its embedded tracks. There is no separate
track-selection dialog. Requests contain exactly the chosen IDs.

Video, sidecars, bitmap subtitles and unknown subtitle formats cannot be extracted;
disabled controls explain the restriction. The frontend mirrors the server's
supported text-codec set. Audio sidecars carry a Merge for playback hint because
they need to be merged into a container to play.

Engine availability, administrator role and move locks gate the actions. Errors
retain the grid selection and show a notification; successful submission clears
selection and refreshes jobs. Active jobs use the inline Conversions section;
completed/cancelled jobs disappear there and remain in Activity. A failed job keeps
its diagnostic visible. Output naming, duplicate detection and sidecar import use
the existing extraction service.

## Over the API

An extracted subtitle is visible in `MediaSources[].MediaStreams` but not fetchable,
as with every sidecar subtitle. Clients reading the folder directly (SMB/NFS) do
get it.

## Testing Expectations

- Simulate a missed terminal event, a transient probe failure and a restart.
  Verify a single version or set of tracks and a bounded retry count.
- Race a cancellation with a late engine result in both orders. Verify the saved
  state survives and the job can be dismissed after import or cancellation.
- Upgrade a database containing completed jobs whose outputs were removed from
  the library but kept on disk. Verify no file returns to the library.

- `TrackExtractionTests` — the whole path against a real database and a recording
  engine: an episode's track landing beside it in the season folder with the job
  attached to the episode, and a series extra refused by name; audio always becoming
  Matroska with its tags on the output entry; each text
  subtitle codec mapping to its file and `mov_text` to the one conversion; a
  picture-based subtitle, an unknown codec and video refused; a sidecar, a stream of
  another version, and an empty selection refused; tracks ordered by container
  position; a track extracted beside an existing sidecar of its cohort taking its
  title as a slug while a lone one keeps the plain form; the job stored as an
  extraction that composes nothing and sends no picture settings; a second job for a
  file one is already writing refused; a track already out refused while its file is
  recorded — including after its job is dismissed and after a partly-failed import —
  and extractable again once removed; a file on disk with no row never written over,
  and the video itself never taken as a name; a produced file becoming an external
  row with the specs from its probe, the label from the job, and an index past 1000
  and past the ones already there; a double import recording it once; and a missing
  output failing the job while the rest is still recorded.
- `SidecarNamingTests` — the widened cohort: a track arriving beside one of its own
  cohort told apart by its title, a name already taken never handed out again, an
  existing sidecar of another cohort not crowding, one crowding every newcomer in its
  own, and a reserved name taken out of circulation without affecting crowding.
- `RemoteTranscodeEngineWireTests` — the outputs travelling under the names the
  engine binds (`path`, not `relativePath`), an extraction sending a null
  `outputPath`, audio and subtitle extractions sending null picture settings, a text
  conversion naming its codec, and an ordinary job keeping its video settings and
  sending no outputs.
- `detail.spec.ts` and `track-actions.test.ts` — exact single/batch selection,
  supported text codecs, disabled unsupported formats, sidecar exclusion and
  successful selection cleanup without another picker.
