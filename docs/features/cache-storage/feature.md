---
created: 2026-08-11
updated: 2026-11-30
summary: Storage exposes safe cleanup for playback indexes and downloaded artwork, with bounded diagnostic writers and verified adoption of historical logs.
---

# Cache Storage

The app declares the Hosty cache directory (docker-host
`docs/features/app-cache-storage/feature.md`) and keeps its remux indexes and
downloaded artwork there: derived, rebuildable data that Hosty persists across
restarts and updates but never backs up. Before this, over a gigabyte of indexes —
and every downloaded poster, backdrop, and person photo — lived under `data/` and
rode along in every backup, including the automatic pre-update snapshot taken while
the app is stopped, where the cost was minutes of downtime on every update.

## Contract

- `manifest.json` declares the `cache` block beside `data`, shaped identically: the
  docker target binds `/app/cache` into the `api` service, the dev target is
  environment-only. Core injects `HOSTY_APP_CACHE_DIR` either way.
- `HostyOptions.AppCacheDir` resolves the root: the injected path when present,
  otherwise the data directory. The fallback covers a Core that predates the cache
  contract and standalone runs — both simply keep the pre-cache layout, everything
  under `data/`, everything backed up.
- `RemuxIndexStore` roots `remux-index/` under that resolved directory. Nothing else
  about the store changed: format, stamps, invalidation, worker, and pruning are as
  [remux-streaming](../remux-streaming/feature.md) describes.
- `JellyfinImageService` roots the artwork cache (`images/`) under the same resolved
  directory. Naming, serving, and the periodic sweep are as
  [storage-and-data](../storage-and-data/feature.md) describes.

## Hosty Storage groups

The manifest labels the actual storage roots for both runtime profiles.

| Group | Location | What happens after loss |
| --- | --- | --- |
| Library and viewing history | `data` | Restore the app backup for the SQLite catalog, viewing history, settings and other durable state. Older installations can also contain legacy diagnostic files here. |
| Downloaded artwork | `cache/images` | The next request fetches remote posters, backdrops or photos using metadata retained in the catalog. An unavailable provider can leave artwork temporarily unavailable. |
| Playback indexes | `cache/remux-index` | The background worker rereads available eligible Matroska media and external audio tracks, one index at a time. Rebuilt indexes occupy space again. |
| Orphaned playback indexes | Counted under playback indexes | No catalog source or external audio row owns these verified files. |
| Playback and request diagnostics | `cache/diagnostics` | Enabled writers create new traces. Older observations cannot be reconstructed. |

An index records source offsets and timing. Original media remains on its catalog mount.
Removing a current index can delay indexed MP4 playback until the worker rebuilds it.
Direct-file playback uses the original file. The worker keeps indexes whose database owners
survive a temporarily unavailable catalog mount. The existing orphan sweep runs once per
process.

## Playback index cleanup

A running installation exposes two disjoint index groups through Core's reviewed storage maintenance
interface. **Clear cache** offers verified orphaned indexes. **Clear nonessential data** also
offers currently referenced indexes with an accessible source eligible for rebuilding. Indexes
with an extant catalog owner outside that rebuildable set stay in place.

Each review can offer up to 128 idle indexes per group. The owner checks the original
installation, caller, selected group, exact cache file identity and current catalog ownership.
A builder holds an exclusive lease through index publication. A remux response keeps read leases
for its source and external audio until disposal. Busy files, replacement files, unknown
entries, links and mounted children stay in place. A request with a retained receipt can finish
after interruption without deleting a new index in the original location. Reviews and receipts
live beside the index directory in the managed cache.

After a referenced index is removed, the background worker discovers the missing index on an
ordinary pass. The worker checks again after an idle delay of up to five minutes, then rebuilds
available sources one at a time. Remux playback waits for each affected index to be ready.
Direct playback keeps using the original media. Disk savings from removing referenced indexes
are temporary because the next successful rebuild uses that space again.

## Artwork cleanup

**Clear cache** offers up to 128 downloaded images in one review. Each candidate has a matching
catalog, collection or person record with an HTTP source that the image service can request again.
The owner excludes external paths, local-only images, retired references, links and unknown files.
A request holds its cache lease across the entire read or download and publication. A sweep or
review needs exclusive access. Applying a review checks the current catalog source and original
file identity again. Replaying a request keeps any subsequently downloaded image.

## Diagnostic retention

When enabled, each writer retains one active file and one previous generation under
`cache/diagnostics`. The per-generation budget is 4 MiB, up to 16 MiB across
`requests.log`, `playback-diagnostics.log` and their `.1` generations. Writers serialize
appends and rotation independently and preserve request credential redaction. Oversized
individual entries produce a short omission record.

Earlier releases wrote exact files with those names in `data` when a sibling `logs`
directory was unavailable, or in that sibling when accessible. New writes use the
diagnostics cache. Before serving requests, an installation with a distinct cache checks those
two names under its data folder and the conventional sibling logs folder when that folder is
visible to the runtime. It archives ordinary single-link files under `cache/diagnostics/legacy`
with their location in the filename. It verifies file identity and SHA-256, flushes the archive
and removes the matching original only after checking it again. A partial copy resumes from
its verified prefix. A conflicting archive, open writer, changed source or unknown file is
preserved. Docker installations cannot adopt host files outside their mounted directories.
The historical archives retain their original bytes separately from the 16 MiB rolling budget.
A legacy file that remains under `data` continues to be included in backups.

## Migration

Startup calls `RemuxIndexStore.MigrateFrom(AppDataDir)` right after schema
migrations, so hours of background walking survive the layout change instead of
being rebuilt. The move is synchronous and one-time: a rename per file on one
filesystem, a copy across the two docker binds. It is idempotent — a crash mid-way
resumes on the next start, a file already at the destination wins, stray `.partial`
leftovers are deleted — and the legacy `data/remux-index/` directory is removed once
emptied, after which every later start returns immediately. When cache and data
resolve to the same root (the fallback), the migration recognizes itself as a no-op.
Each file crosses the bind staged through a sibling temp name, appearing at its
final name only via a same-volume rename — an interrupted copy can never masquerade
as a migrated file. The whole pass is best-effort: a filesystem surprise is logged
and skipped, and startup never fails over rebuildable data.

Cached artwork migrates right after, by the same rules:
`JellyfinImageService.MigrateCache` moves `data/images/` the way `MigrateFrom`
moves the indexes, with one addition — `ImageAsset.LocalPath` pins absolute paths
into the legacy directory, so the migration repoints those rows before removing
it. Without that every migrated file would read as a cache miss and be fetched
again.

A restore of an old backup can make the database older than the cache; the store's
per-file stamps (source length and mtime, checked on every load) already answer
that — a stale index reads as absent and rebuilds. For artwork the same restore
reads as cache misses that refetch, and the sweep reclaims whatever the restored
database no longer names.

In a managed Core fixture, a Storage review identified one 13-byte downloadable poster.
Applying the review preserved a local-only image. Replaying it preserved the new bytes at
the original poster path. Both historical diagnostic streams moved byte-for-byte. The Core
archive retained the catalog and excluded the migrated logs, artwork and cleanup receipts.

## Testing Expectations

- `RotatingDiagnosticLogTests` exercises concurrent appends, bounded generations, oversized
  entries, exact legacy adoption, active writers, divergent archives and recovery of interrupted transfers.
- `RemuxIndexServiceTests` exercises both cleanup groups with real temporary Matroska indexes,
  replay after interruption, replacement and active-use protection, automatic rediscovery,
  and rebuilding while preserving catalog rows and original source bytes.
- `RemuxStreamServiceTests` verifies that an actual remux response holds its lease until disposal.
- `JellyfinCatalogArtworkTests` exercises an actual cache miss with an in-flight download and the exclusive cleanup fence, refetch through the catalog's
  retained image URL and reuse on the next request.

- `HostyOptionsTests` — cache root resolution: injected path preferred, data
  directory fallback.
- `RemuxIndexStoreTests` — migration: moves indexes and removes the legacy
  directory; destination wins on a double-sided id and a re-run is a no-op; a
  shared root (the fallback) moves and deletes nothing.
- `ImageCacheMigrationTests` — artwork migration: moves files, repoints
  `LocalPath` rows, and removes the legacy directory; destination wins and a
  re-run is a no-op; a shared root moves, deletes, and repoints nothing.
- `ImageCacheSweeperTests` — the sweep follows the cache directory: the fixture
  roots `images/` under a cache directory distinct from data.
