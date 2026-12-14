import type { IndexingStatus } from "./indexing";
// Typed client for the Media Server backend, reached through the same-origin BFF proxy
// (`/api/proxy/...` → internal `api` service). All calls carry the validated Host identity.

import { apiFetch, apiJson } from "@/lib/api";

const BASE = "/api/proxy/api";

export type CatalogType = "Movie" | "Series" | "Anime";

export interface Catalog {
  readOnly?: boolean;
  id: string;
  name: string;
  type: CatalogType;
  // Absolute path in the runtime the API is currently running under, resolved from the mount label —
  // it differs between the dev and docker runtimes for one and the same catalog.
  root: string;
  // The catalog's durable location: the Hosty mount label plus the path within it ("" = the mount root).
  // Null on standalone runs, where the operator gave a free-text absolute root.
  mountLabel: string | null;
  mountRelativePath: string | null;
  namingTemplate: string;
  defaultKeepSeeding: boolean;
  metadataLanguage: string | null;
  freeBytes: number;
  online: boolean;
  // No mount of this runtime holds the catalog (its mount was removed or renamed, or the catalog was
  // created under the other runtime profile). File-backed actions are unavailable as when offline, but
  // the fix is to re-anchor it onto a mount rather than to reconnect a volume.
  unanchored: boolean;
  createdAt: string;
  updatedAt: string;
}

// A catalog-root mount the operator may place catalogs under. `path` is the absolute base the
// backend sees (a container path under docker, the host path under the dev runtime); `label` is a
// friendly name derived from it for the mount picker.
export interface CatalogMount {
  label: string;
  path: string;
}

// One catalog's footprint within a volume (`usedBytes` ≈ sum of tracked media sizes; approximate).
export interface CatalogUsageEntry {
  id: string;
  name: string;
  type: CatalogType;
  usedBytes: number;
}

// Per-volume storage usage: each catalog's footprint + free space. The bar scales to Σ(used) + free.
export interface CatalogVolumeUsage {
  label: string;
  freeBytes: number;
  catalogs: CatalogUsageEntry[];
}

// Location is given either as a mount (`mountLabel` + `relativePath`, the normal case) or as a
// free-text absolute `root` for standalone runs where no mounts are injected.
export interface CreateCatalogInput {
  readOnly?: boolean;
  name: string;
  type: CatalogType;
  root?: string;
  mountLabel?: string;
  relativePath?: string;
  namingTemplate?: string;
  defaultKeepSeeding: boolean;
  metadataLanguage?: string | null;
}

export interface AnchorCatalogInput {
  mountLabel: string;
  relativePath: string;
}

export interface Download {
  id: string;
  infoHash: string;
  name: string | null;
  catalogId: string;
  state: string;
  keepSeeding: boolean;
  placementStarted?: boolean;
  stopRequested?: boolean;
  cleanupPending?: boolean;
  retentionError?: string | null;
  placementBytes?: number;
  placementTotalBytes?: number;
  addedAt: string;
  completedAt: string | null;
  engineState: string | null;
  percentComplete: number | null;
  downloadRateBytesPerSecond: number | null;
  uploadRateBytesPerSecond: number | null;
  ratio: number | null;
  peers: number | null;
  sizeBytes: number | null;
  // Extended live stats (null when the engine has no active manager for this download).
  seeds: number | null;
  leeches: number | null;
  availablePeers: number | null;
  downloadedBytes: number | null;
  uploadedBytes: number | null;
  remainingBytes: number | null;
  totalPieces: number | null;
  completePieces: number | null;
  etaSeconds: number | null;
}

export interface AddTorrentInput {
  catalogId: string;
  magnet?: string;
  torrentFileBase64?: string;
  keepSeeding?: boolean;
}

// Engine-wide VPN tunnel status. `connected` is the primary signal; `exitIp`/`exitCountry` are a
// best-effort proof that traffic egresses through the tunnel and may be null. The whole object is null
// when downloading runs in-process (no VPN to report) — the UI hides the indicator in that case.
export interface VpnStatus {
  connected: boolean;
  tunnelInterface: string | null;
  tunnelAddress: string | null;
  exitIp: string | null;
  exitCountry: string | null;
  checkedAt: string;
  // The engine's OpenVPN profile trio (torrent-engine 0.8.0+): the profile that runs, the one a switch is
  // moving to, and why the last start or switch failed. All null against an older engine.
  profile: string | null;
  pendingProfile: string | null;
  lastError: string | null;
}

// One OpenVPN profile in the engine's profiles folder: its id (the file name without extension) and the
// host[:port] of its first `remote` line — a label for the picker, never the file contents.
export interface VpnProfile {
  id: string;
  remote: string | null;
}

// The engine's profiles and the one it runs. The whole object is null when no engine reports them
// (downloading disabled, or an engine older than 0.8.0) — the picker then has nothing to offer.
export interface VpnProfiles {
  active: string | null;
  profiles: VpnProfile[];
}

// Engine-wide DHT health. `enabled` is the engine's setting; `running` means enabled *and* an engine is
// actually running it (the engine is recycled while nothing downloads, so idle reports false). `state` is
// MonoTorrent's NotReady/Initialising/Ready while running, else null. The whole object is null when
// downloading is disabled or the engine predates /dht — the UI hides the indicator in that case.
export interface DhtStatus {
  enabled: boolean;
  running: boolean;
  state: string | null;
  nodeCount: number;
}

// Where an already-mapped source file points. provider/providerId carry the identity used for the
// mapping (an episode's identity is its series' provider reference) so the review dialog can pre-select
// the same series; null for extras, which have no provider identity of their own.
export interface IngestAssignedMedia {
  kind: string;
  title: string;
  season: number | null;
  episode: number | null;
  seriesTitle: string | null;
  provider: string | null;
  providerId: string | null;
}

export interface IngestSourceFile {
  id: string;
  relativePath: string;
  sizeBytes: number;
  assignmentStatus: string;
  mediaItemId: string | null;
  // "Audio" or "Subtitle" for a companion track riding alongside the videos (an .mka dub, a .srt), null
  // for content: matching one to an episode/movie means "place it beside that item's video file" rather
  // than importing it as an item of its own.
  companionKind: "Audio" | "Subtitle" | null;
  // The current mapping for a Confirmed file (shown and re-decidable while the batch is in review).
  assigned: IngestAssignedMedia | null;
  // Name-parsed hints from the backend (computed from relativePath) used to pre-fill the review dialog:
  // the corrected title to search, and per-file season/episode. season/episode are null for movies or
  // when the filename has no SxxEyy pattern.
  parsedTitle: string;
  parsedYear: number | null;
  parsedSeason: number | null;
  parsedEpisode: number | null;
  // Extras classification (creditless OP/EDs, PVs, menus, …), null for regular content. When set, the
  // review dialog pre-suggests attaching the file to its series as an extra titled extraTitle — or
  // skipping it when extraSuggestSkip is true (disc menus, commercials).
  extraKind: string | null;
  extraTitle: string | null;
  extraSuggestSkip: boolean;
}

export interface MetadataCandidate {
  reference: { provider: string; id: string };
  title: string;
  year: number | null;
  score: number;
  // Ready-to-render poster thumbnail URL, or null when the provider returned no poster.
  posterUrl: string | null;
}

export interface IngestItem {
  id: string;
  catalogId: string;
  downloadId: string | null;
  downloadName: string | null;
  mediaTitle: string | null;
  mediaItemId: string | null;
  // Operator-pinned target identity (null when nothing is pinned): Identify resolves straight to it instead
  // of parsing + searching. targetKind is "Movie" or "Series".
  targetProvider: string | null;
  targetProviderId: string | null;
  targetKind: string | null;
  targetTitle: string | null;
  targetYear: number | null;
  stage: string;
  status: string;
  attemptCount: number;
  stagesCompleted: string[];
  lastError: string | null;
  nextAttemptAt: string | null;
  // Set while the item is parked because its title already lives in another catalog: that catalog, and
  // the destination retargetIngest re-homes this download to. canRetarget is false when the files were
  // picked up by a catalog scan rather than staged by a download — those cannot be re-homed, and the
  // repair is to move the existing title into this catalog instead.
  conflictCatalogId: string | null;
  canRetarget: boolean;
  reviewCandidates: MetadataCandidate[];
  sourceFiles: IngestSourceFile[];
  createdAt: string;
  updatedAt: string;
}

// One confirmed identity (the series for episodes, the movie itself otherwise) and the files it applies
// to — only the per-file season/episode vary within a group. Files already auto-matched may be re-matched
// this way while the item is still in review.
export interface MatchGroupInput {
  kind: "Movie" | "Episode";
  provider: string;
  providerId: string;
  title: string;
  year?: number | null;
  files: { sourceFileId: string; season?: number | null; episode?: number | null }[];
}

// Either the legacy single-identity shape (one movie/series for the whole batch) or identity groups —
// a franchise pack maps each file group to its own movie in one request, so the pipeline re-drives once.
// The kind is narrowed to what the endpoint accepts: the other kinds are containers/extras the resolver
// would silently treat as a movie, so it rejects them.
export type MatchInput = MatchGroupInput | { groups: MatchGroupInput[] };

export interface MetadataSearchInput {
  title: string;
  year?: number | null;
  kind?: "Movie" | "Series" | "Season" | "Episode" | "Video" | null;
}

// Attaches NeedsReview files to a series (by provider identity) as playable extras. season optionally
// parents them under that season; each file's own title derives server-side from its classification.
export interface AssignExtrasInput {
  sourceFileIds: string[];
  provider: string;
  providerId: string;
  title: string;
  year?: number | null;
  season?: number | null;
}

// Pins a target identity on an ingest item before/while it downloads so Identify resolves straight to it.
// kind is the movie's own kind, or the owning series (per-file season/episode still come from the file name).
export interface PinInput {
  provider: string;
  providerId: string;
  kind: "Movie" | "Series";
  title: string;
  year?: number | null;
}

// Operator-editable application settings (persisted server-side, distinct from manifest config).
export interface AppSettings {
  // Release-group / tag tokens stripped from a file name before metadata identification.
  customReleaseGroups: string[];
}

export interface JackettConnectionInput {
  baseUrl: string;
  apiKey?: string;
}

export interface IndexerSettings {
  baseUrl: string | null;
  hasApiKey: boolean;
  all: boolean;
  selectedIds: string[];
  legacyConfigured: boolean;
}

export interface JackettIndexer {
  id: string;
  name: string;
}

// Reassigns an already-published leaf (movie/episode) to a corrected identity; the backend rebuilds the
// library hardlink and prunes the orphaned old item. For episodes, the identity is the owning *series*
// plus season/episode numbers (same shape the ingest match uses).
export interface RemapInput {
  kind: "Movie" | "Episode";
  provider: string;
  providerId: string;
  title: string;
  year?: number | null;
  season?: number | null;
  episode?: number | null;
}

// Surface-neutral per-user playback state carried by every library DTO (mirrors the api UserItemDataDto).
export interface UserItemData {
  key: string;
  playbackPositionTicks: number;
  playCount: number;
  isFavorite: boolean;
  played: boolean;
  playedPercentage: number | null;
  lastPlayedDate: string | null;
  lastWatchedAt?: string | null;
  unplayedItemCount: number | null;
  // The user's own 1-5 star verdict, or null when unrated. Named apart from the community rating on
  // the item itself, and from Jellyfin's own 0-10 `Rating` on user data.
  userRating: number | null;
}

export interface LibraryItem {
  id: string;
  publicId: string | null;
  catalogId: string;
  kind: string;
  title: string;
  year: number | null;
  posterUrl: string | null;
  userData: UserItemData | null;
  videoFormats?: string[] | null;
}

export interface ListLibraryOptions {
  kind?: "Movie" | "Series";
  catalogId?: string;
}

// A movie franchise/collection tile for the Collections grid (TMDb belongs_to_collection).
export interface CollectionSummary {
  id: string;
  name: string;
  posterUrl: string | null;
  itemCount: number;
}

// A collection detail: the franchise artwork plus its in-library movies as library cards.
export interface CollectionDetail {
  id: string;
  name: string;
  posterUrl: string | null;
  backdropUrl: string | null;
  items: LibraryItem[];
}

export interface DolbyVisionDetail {
  /** 5, 7 or 8 in practice. */
  profile: number;
  level: number;
  /** What the base layer is on its own: 1 HDR10 (8.1), 2 SDR (8.2), 4 HLG (8.4), 6 a UHD Blu-ray's HDR10 under profile 7. */
  blCompatibilityId: number;
  /** An enhancement layer is present — the mark of profile 7's dual layer. */
  enhancementLayer: boolean;
}

export interface MediaStream {
  indexing?: IndexingStatus | null;
  /** Addressable because a sidecar is a file of its own — it can be merged in or removed independently. */
  id: string;
  type: string;
  index: number;
  codec: string | null;
  language: string | null;
  displayTitle: string | null;
  title: string | null;
  width: number | null;
  height: number | null;
  hdrFormat: string | null;
  /**
   * The Dolby Vision configuration record, beside the flat hdrFormat: what tells a dual-layer profile 7 (a
   * UHD Blu-ray remux, which Apple TV and Infuse play as HDR10) from a single-layer 8.1 (which they play as
   * Dolby Vision). Null for anything that is not Dolby Vision, and for a row probed before it was recorded.
   */
  dolbyVision: DolbyVisionDetail | null;
  channels: number | null;
  // Secondary specs shown under each track: codec profile, video frame rate, bit depth, audio sample rate (Hz).
  profile: string | null;
  frameRate: number | null;
  bitDepth: number | null;
  sampleRate: number | null;
  /** This track's own bitrate in bits per second — what it costs, as against what the whole file does. Null
   *  when the source states none, which is an answer in itself: it must not be inferred from the overall
   *  rate, so anything sized from it is absent rather than guessed. */
  bitrate: number | null;
  isDefault: boolean;
  isForced: boolean;
  isExternal: boolean;
  /** A sidecar's own file name (with extension); null for an embedded track. */
  fileName: string | null;
}

export interface LibraryMediaSource {
  sourceKind?: "File" | "Bluray";
  playbackAvailability?: "File" | "RequiresConversion";
  indexing?: IndexingStatus | null;
  id: string;
  versionName: string | null;
  // On-disk file name (with extension); read-only, shown to tell sources apart.
  fileName: string;
  container: string;
  sizeBytes: number;
  bitrate: number | null;
  durationTicks: number;
  streams: MediaStream[];
}

export interface SeasonSummary {
  id: string;
  publicId: string | null;
  seasonNumber: number | null;
  title: string;
  episodeCount: number;
  userData: UserItemData | null;
}

export interface MovieWatchEntry { id: string; watchedAt: string | null }
export interface MovieWatchHistoryPage {
  entries: MovieWatchEntry[]; undated: MovieWatchEntry[];
  total: number; datedTotal: number; offset: number; limit: number;
}
export interface RelatedMoviesPage { collectionName: string | null; items: LibraryItem[] }

export interface LibraryDetail {
  removedAt?: string | null;
  id: string;
  publicId: string | null;
  tmdbId: string | null;
  catalogId: string | null;
  // Name and root host path of the catalog this item lives in.
  catalogName: string;
  catalogRoot: string;
  kind: string;
  title: string;
  originalTitle: string | null;
  year: number | null;
  overview: string | null;
  tagline: string | null;
  genres: string[];
  officialRating: string | null;
  communityRating: number | null;
  runtimeTicks: number | null;
  indexNumber: number | null;
  // Last episode covered when one file holds a consecutive range (S01E01-E02); null for a single episode.
  indexNumberEnd: number | null;
  parentIndexNumber: number | null;
  posterUrl: string | null;
  backdropUrl: string | null;
  // TMDb title logo (styled title as a transparent PNG), language-matched when available.
  logoUrl: string | null;
  libraryPath: string | null;
  // Catalog-root-relative folder that holds this title's files; null when nothing is on disk yet.
  contentPath: string | null;
  userData: UserItemData | null;
  // The source pinned to play by default (first in `mediaSources`); null when no preference is set.
  defaultSourceId: string | null;
  mediaSources: LibraryMediaSource[];
  seasons: SeasonSummary[] | null;
  // Distributor/network logos (Netflix, Apple TV+, …) for series; null for movies.
  networks: Network[] | null;
  // Production status (Released, Ended, Returning Series, …).
  status: string | null;
  // Number of community ratings backing `communityRating`.
  voteCount: number | null;
  // Total seasons/episodes per TMDb (series only).
  seasonCount: number | null;
  episodeCount: number | null;
  // Franchise/collection a movie belongs to (e.g. "The Lord of the Rings Collection").
  collectionName: string | null;
  homepage: string | null;
  // IMDb id (tt…) for cross-linking.
  imdbId: string | null;
  // Best YouTube trailer URL, or null when none.
  trailerUrl: string | null;
  cast: CastMember[];
  // Director(s) for movies.
  directors: string[];
  // Creator(s) for series.
  creators: string[];
  // Production companies / studios.
  studios: Studio[];
  // TMDb keyword tags.
  keywords: string[];
}

// What the preview dialog shows about a title the instance may not hold. Field names match `LibraryDetail`
// wherever they overlap, so both render through the same formatting helpers. It carries nothing about
// playback, versions or files: those exist only for a held title, and `inLibrary`/`mediaItemId` link to its
// full detail page instead.
export interface TitlePreview {
  provider: string;
  providerId: string;
  kind: string;
  title: string;
  originalTitle: string | null;
  year: number | null;
  overview: string | null;
  tagline: string | null;
  genres: string[];
  posterUrl: string | null;
  backdropUrl: string | null;
  officialRating: string | null;
  communityRating: number | null;
  voteCount: number | null;
  runtimeTicks: number | null;
  // Production status (Released, Ended, Returning Series, …).
  status: string | null;
  // Totals per the provider (series only); the instance may hold fewer, or none.
  seasonCount: number | null;
  episodeCount: number | null;
  directors: string[];
  creators: string[];
  cast: CastMember[];
  trailerUrl: string | null;
  imdbId: string | null;
  homepage: string | null;
  inLibrary: boolean;
  mediaItemId: string | null;
}

interface ReleaseSearchResult {
  id: string;
  title: string;
  source: string;
  quality: string | null;
  sizeBytes: number | null;
  seeders: number | null;
  detailsUrl?: string | null;
}

interface ReleaseSearchResponse {
  configured: boolean;
  releases: ReleaseSearchResult[];
  failedTrackers?: string[];
}

export interface ReleaseSearchMovie {
  title: string;
  year?: number | null;
  tmdbId?: string | null;
  imdbId?: string | null;
}

// One artwork candidate an item holds. `language` is the provider's tag for the language of the text
// printed on the image — null when it carries none, which is what makes a poster hard to identify and a
// backdrop good. `selected` marks the one the surfaces show today, `pinned` the operator's own choice.
export interface ItemImage {
  type: "Primary" | "Backdrop" | "Logo";
  tag: string;
  url: string;
  language: string | null;
  sortOrder: number;
  pinned: boolean;
  selected: boolean;
}

// A TV network/distributor surfaced on series detail.
export interface Network {
  name: string;
  logoUrl: string | null;
}

// A production company / studio (same shape as Network).
export interface Studio {
  name: string;
  logoUrl: string | null;
}

// A cast member: actor, the character they play (when known), and a profile photo. `provider`/
// `providerId` are the stable person identity used to link to the person page; cast is read from the
// Person join server-side, so the identity is always present.
export interface CastMember {
  provider: string;
  providerId: string;
  name: string;
  character: string | null;
  profileUrl: string | null;
}

// One entry in a person's filmography: a movie or series in the library they're credited on. `id` is the
// media item id and doubles as the detail-page navigation target.
export interface PersonFilmographyEntry {
  id: string;
  kind: string;
  title: string;
  year: number | null;
  posterUrl: string | null;
  // The portrayed character for a cast credit; null for crew.
  character: string | null;
  // The crew job (e.g. "Director") for a crew credit; null for cast.
  job: string | null;
}

// A person's crew filmography for one department (e.g. "Directing"), entries newest first.
export interface PersonCrewGroup {
  department: string;
  credits: PersonFilmographyEntry[];
}

// A person page: provider-identified details plus their filmography within the library, split into cast
// (acting) credits and crew credits grouped by department.
export interface Person {
  provider: string;
  providerId: string;
  name: string;
  profileUrl: string | null;
  biography: string | null;
  knownForDepartment: string | null;
  // Birth/death dates as the provider returns them (e.g. "1974-11-11"); null when unknown.
  birthday: string | null;
  deathday: string | null;
  placeOfBirth: string | null;
  cast: PersonFilmographyEntry[];
  crew: PersonCrewGroup[];
}

// What an episode/season delete took beyond its target: a season emptied by the delete is pruned, and so is
// a series left with nothing under it.
export interface ChildDeleteResult {
  seasonRemoved: boolean;
  seriesRemoved: boolean;
}

export interface Episode {
  id: string;
  publicId: string | null;
  seriesTmdbId: string | null;
  // The season item this episode belongs to — what a "delete this season" action targets. Null only for an
  // episode published without a season row, which then simply offers no season-level action.
  seasonId: string | null;
  seasonNumber: number | null;
  episodeNumber: number | null;
  // Last episode covered when this one file holds a consecutive range (a "double episode"): the item is
  // numbered 1 with `episodeNumberEnd` 2 and there is no separate item for episode 2. Null otherwise.
  // `title` stays the first episode's — the provider has no combined title for the range.
  episodeNumberEnd: number | null;
  title: string;
  overview: string | null;
  runtimeTicks: number | null;
  posterUrl: string | null;
  userData: UserItemData | null;
  /** What is on disk for this episode — the Episodes tab's summary line. Null when it has no source. */
  media: EpisodeMediaSummary | null;
  /** When the episode first aired, as the provider records it; null when it has no metadata yet. */
  airDate: string | null;
  /** The episode's still — its 16:9 preview frame — as a remote URL; null when none was fetched. */
  stillUrl: string | null;
}

/**
 * An episode's media at a glance. The codec, height, dynamic range and size are the default version's — the
 * file a player starts on — while `versionCount` counts every version. The full surface is the episode's
 * own detail (`getLibraryDetail(episodeId)`), fetched when the row is expanded.
 */
export interface EpisodeMediaSummary {
  versionCount: number;
  videoCodec: string | null;
  height: number | null;
  hdrFormat: string | null;
  dolbyVision: DolbyVisionDetail | null;
  sizeBytes: number;
}

// A Home-rail leaf (movie/episode) with its detail-page navigation target resolved.
export interface LibraryRailItem {
  id: string;
  kind: string;
  navId: string;
  navKind: string;
  title: string;
  subtitle: string | null;
  posterUrl: string | null;
  userData: UserItemData | null;
}

// Jellyfin/Infuse access credential (managed by the signed-in user).
export interface JellyfinCredentialStatus {
  hasCredential: boolean;
  username: string | null;
  createdAt: string | null;
  lastUsedAt: string | null;
  locked: boolean;
  permanentlyLocked: boolean;
  serverUrl: string | null;
}

export interface JellyfinCredentialSecret {
  username: string;
  pin: string | null;
  serverUrl: string | null;
}

/** One completed play on the Watched calendar. Episodes carry their series' title and poster. */
export interface WatchHistoryCalendarEvent {
  entryId: string;
  watchedAt: string;
  mediaItemId: string;
  publicId: string | null;
  kind: "Movie" | "Episode";
  title: string;
  posterUrl: string | null;
  seriesId: string | null;
  seriesTitle: string | null;
  seasonNumber: number | null;
  episodeNumber: number | null;
  origin: "LocalPlayback" | "Manual" | "ProviderSync" | "Legacy";
}

export type RecommendationKind = "Movie" | "Series";

/** One card in the recommendations feed. */
export interface Recommendation {
  kind: RecommendationKind;
  tmdbId: string;
  title: string;
  year: number | null;
  posterUrl: string | null;
  /** Whether this instance holds it — the difference between "play" and "go find". */
  inLibrary: boolean;
  /** The detail routes are `{id:guid}` and resolve by this — a public id would never match. */
  mediaItemId: string | null;
  /** Why it is here, as data — the server never composes the sentence. Null when nothing could say. */
  reason: RecommendationReason | null;
}

/**
 * Why a card is in the feed.
 *
 * Structured rather than a ready-made sentence: the server knows what produced a candidate, and only
 * the client knows how its own surface phrases things and how much room the line has.
 */
export interface RecommendationReason {
  kind: "seed" | "rated-seed" | "franchise" | "person" | "in-library" | "taste";
  detail: string | null;
  rating: number | null;
}

/** The reason as one short line, or null when there is nothing worth saying. */
export function reasonText(reason: RecommendationReason | null): string | null {
  if (!reason) return null;
  switch (reason.kind) {
    case "rated-seed":
      // Without stars there is nothing a star phrasing can say, so fall back to the plain watch —
      // "you rated this null★" is worse than saying less.
      if (!reason.detail) return null;
      return reason.rating == null
        ? `Because you watched ${reason.detail}`
        : `Because you rated ${reason.detail} ${reason.rating}★`;
    case "seed":
      return reason.detail ? `Because you watched ${reason.detail}` : null;
    case "franchise":
      return reason.detail ? `Next in ${reason.detail}` : "Next in a series you started";
    case "person":
      return reason.detail ? `More from ${reason.detail}` : null;
    case "in-library":
      return "Already in your library";
    case "taste":
      return "Matches what you watch";
  }
}

export interface RecommendationFeed {
  items: Recommendation[];
  /** Where this user's Popular ↔ Deep cuts dial sits. 0 leaves TMDb's own ordering alone. */
  popularityBias: number;
  /** The dial's far end, so the control does not hardcode the server's range. */
  maxPopularityBias: number;
  /**
   * Which question the feed answered: "history" is the ordinary case, "library" means the viewer has
   * watched nothing and the instance answered from what it holds. Null when there was nothing to say.
   */
  rung: "history" | "library" | null;
}

/** A watched mark with no date: shown in a list, never placed on a guessed day. */
export interface WatchHistoryUndatedEntry {
  entryId: string;
  mediaItemId: string;
  publicId: string | null;
  kind: "Movie" | "Episode";
  title: string;
  posterUrl: string | null;
  seriesTitle: string | null;
  seasonNumber: number | null;
  episodeNumber: number | null;
  origin: "LocalPlayback" | "Manual" | "ProviderSync" | "Legacy";
}

export interface WatchHistoryUndatedPage {
  entries: WatchHistoryUndatedEntry[];
  /** How many undated marks exist in the requested scope; `entries` is capped below this. */
  total: number;
}

export interface WatchHistoryCalendarResponse {
  events: WatchHistoryCalendarEvent[];
  /** Timeless marks get no date, so they are counted per kind instead of placed on the grid. */
  undated: { movies: number; episodes: number };
  /** The most recent dated play overall — lets an empty month offer a jump. */
  latestWatchedAt: string | null;
}

/** An app user whose watch history an administrator can view. */
export interface WatchHistoryUser {
  id: number;
  displayName: string;
  isCurrentUser: boolean;
}

/**
 * What one catalog's scan found and did. `offline` means its storage could not be read at all — the
 * counts are then zero because the scan declined to act, not because there was nothing to do.
 */
export interface CatalogScanReport {
  catalogId: string;
  catalogName: string;
  offline: boolean;
  filesScanned: number;
  imported: number;
  skipped: number;
  sourcesChecked: number;
  missingFiles: number;
  /** Gone files whose item kept another version and survived. */
  versionsRemoved: number;
  sidecarsRemoved: number;
  /** Titles that left the library but kept their watch history as tombstones. */
  titlesGhosted: number;
  /** Titles nobody had watched, rated or favorited, deleted outright. */
  titlesPurged: number;
  missingPaths: string[];
}

/** Every catalog scanned in one pass, with the totals the UI reports. */
export interface LibraryScanReport {
  catalogs: CatalogScanReport[];
  catalogsScanned: number;
  catalogsOffline: number;
  imported: number;
  sourcesChecked: number;
  missingFiles: number;
  versionsRemoved: number;
  sidecarsRemoved: number;
  titlesGhosted: number;
  titlesPurged: number;
}

// A tombstoned movie/series: deleted from the library but kept because watch history or favorites
// still reference it. The signal summary is the signed-in user's.
export interface RemovedTitle {
  id: string;
  kind: "Movie" | "Series";
  title: string;
  year: number | null;
  posterUrl: string | null;
  removedAt: string;
  isFavorite: boolean;
  playCount: number;
  lastWatchedAt: string | null;
  userRating: number | null;
}

// Result of a per-catalog import scan: orphan media files under the root are ingested from identify.
export interface LibraryImportReport {
  filesScanned: number;
  imported: number;
  skipped: number;
}

// A catalog whose metadata refresh is currently in flight, with its job id and 0–100 progress.
export interface CatalogRefreshJob {
  catalogId: string;
  jobId: string;
  progress: number;
}

// A move of a top-level item into another catalog that's currently in flight, with its 0–100 progress and
// the labels the Activity view shows. title/targetCatalogName are null for a move stranded by a restart.
// bytesPerSecond/etaSeconds are the live copy throughput, pushed on each progress tick over SSE; they're
// absent until the first tick (and always for an instant same-volume rename).
export interface LibraryMoveJob {
  itemId: string;
  jobId: string;
  progress: number;
  title: string | null;
  targetCatalogName: string | null;
  bytesPerSecond?: number | null;
  etaSeconds?: number | null;
  // True while the move is admitted but waiting behind the one that's actively copying (moves run one at a
  // time). Comes from the seeded active list; a progress tick proves it's running and clears it.
  queued?: boolean;
}

async function send(path: string, method: string, body?: unknown): Promise<void> {
  await apiFetch(`${BASE}${path}`, {
    method,
    headers: body ? { "content-type": "application/json" } : undefined,
    body: body ? JSON.stringify(body) : undefined,
  });
}

export type EncoderQualityParameter = "crf" | "qp" | "q:v";

export interface EncoderQualityOption {
  videoCodec: "hevc" | "h264";
  hardwareAcceleration: "none" | "vaapi" | "amf" | "videotoolbox";
  parameter: EncoderQualityParameter;
  min: number;
  max: number;
  step: number;
  defaultValue: number;
}

// A transcode job: re-encode one movie source into a sibling version, run by the external
// transcode-engine. Persisted facts plus the live engine snapshot (fps/speed/eta/outputSize are null
// unless the job is running).
export interface TranscodeJob {
  outputMountLabel?: string | null;
  id: string;
  engineJobId: string;
  mediaSourceId: string;
  mediaItemId: string;
  /**
   * "Convert" composes one output file that becomes a new version; "Extract" writes chosen tracks out as
   * files beside the source, which become sidecars of it. Both share this queue and report progress alike.
   */
  kind: string;
  name: string | null;
  inputPath: string;
  /** The composed output; null for an extraction, which produces no single file. */
  outputPath: string | null;
  /** Every file the job produces — one entry for a conversion, one per track for an extraction. */
  outputPaths: string[];
  videoCodec: string;
  hardwareAcceleration: string;
  /** "highest" | "high" | "balanced" | "small"; null when using a native quality value or copying video. */
  qualityLevel: string | null;
  encoderQuality?: number | null;
  encoderQualityParameter?: EncoderQualityParameter | null;
  /** How many audio tracks this job re-encoded rather than copied. */
  reEncodedAudioTracks: number;
  /** "toProfile81" when the copy also rewrote the picture's Dolby Vision to profile 8.1; null otherwise. */
  dolbyVision: string | null;
  state: string;
  percentComplete: number;
  error: string | null;
  createdAt: string;
  completedAt: string | null;
  fps: number | null;
  speed: number | null;
  etaSeconds: number | null;
  outputSizeBytes: number | null;
}

export interface CreateTranscodeInput {
  outputMountLabel?: string;
  /** Output version label and filename suffix; omission keeps automatic naming. */
  versionName?: string;
  videoStreamIndex?: number;
  sourceId: string;
  videoCodec?: string;
  hardwareAcceleration?: string;
  /** Legacy presets mapped to each encoder by the engine. Rejected when videoCodec is "copy". */
  qualityLevel?: string | null;
  /** Native quality value for the selected codec and encoder. Mutually exclusive with qualityLevel. */
  encoderQuality?: number | null;
  /** Downscale target height; omit to keep the source resolution. Ignored when videoCodec is "copy". */
  maxHeight?: number | null;
  /** Source stream indexes to copy; omit to copy all of that type. */
  audioStreamIndexes?: number[];
  subtitleStreamIndexes?: number[];
  /** Mark one copied track as the container default. */
  defaultAudioStreamIndex?: number | null;
  defaultSubtitleStreamIndex?: number | null;
  /**
   * External stream ids of this source — sidecar dubs and subtitles beside the file — whose tracks join the
   * output. Naming any makes the job a merge, which says nothing about the video: a merge may re-encode too.
   * It only changes the default — a merge with no `videoCodec` copies, where a plain job encodes. The
   * sidecars are not consumed; the merge writes a new version alongside them.
   */
  mergeStreamIds?: string[];
  /**
   * Corrections to a track's name written into the output. Only what actually changed is sent — an
   * untouched field keeps whatever the source stream carries. There is no standalone rename: changing
   * metadata alone still rewrites the file, so editing rides along with a job.
   */
  metadataEdits?: { streamId: string; language?: string; title?: string }[];
  /**
   * "keep" (default) or "toProfile81": rewrite a dual-layer Dolby Vision profile 7 picture to single-layer
   * profile 8.1 while it is copied — the form Apple TV and Infuse play as Dolby Vision. Refused with a
   * re-encode, on a version that is not profile 7, and by an engine without the tools.
   */
  dolbyVision?: "keep" | "toProfile81";
  /**
   * Audio tracks to re-encode rather than copy, named by stream id. Per track, because one file's tracks
   * want opposite answers — a lossless multichannel dub is most of a remux's size, while the original
   * track beside it must not be touched. Independent of what happens to the picture, so shrinking only the
   * audio is one job. `bitrate` is kbps; omit it to let the encoder scale one to the channel count.
   */
  audioTargets?: { streamId: string; codec: string; bitrate?: number | null }[];
}

/**
 * Writes chosen tracks of a version out as files beside it — the inverse of a merge.
 *
 * `streamIds` names the container's **own** audio and subtitle streams. Each becomes a file under the sidecar
 * naming convention and is recorded as an external stream of the same version. The container is not touched,
 * so a track exists in both places afterwards; dropping one from the container is a conversion.
 */
export interface ExtractTracksInput {
  sourceId: string;
  streamIds: string[];
}

export const mediaServer = {
  listCatalogs: () => apiJson<Catalog[]>(`${BASE}/catalogs`),
  listCatalogMounts: () => apiJson<CatalogMount[]>(`${BASE}/catalogs/mounts`),
  listCatalogUsage: () => apiJson<CatalogVolumeUsage[]>(`${BASE}/catalogs/usage`),
  createCatalog: (input: CreateCatalogInput) =>
    apiJson<Catalog>(`${BASE}/catalogs`, {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify(input),
    }),
  // Re-points a catalog at a mount — for a renamed mount, a moved volume, or a catalog whose stored
  // location the current runtime cannot see (`unanchored`).
  anchorCatalog: (id: string, input: AnchorCatalogInput) =>
    apiJson<Catalog>(`${BASE}/catalogs/${id}/anchor`, {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify(input),
    }),
  deleteCatalog: (id: string) => send(`/catalogs/${id}`, "DELETE"),
  // Sync a catalog with its disk: import new media, and remove the rows whose files are gone (keeping
  // as tombstones the titles someone watched, rated or favorited). The caller waits for the report.
  scanCatalog: (id: string) => apiJson<CatalogScanReport>(`${BASE}/catalogs/${id}/scan`, { method: "POST" }),
  scanAllCatalogs: () => apiJson<LibraryScanReport>(`${BASE}/catalogs/scan`, { method: "POST" }),
  // Kick off a background refresh of every identified item's metadata in the catalog; progress streams over SSE.
  refreshCatalogMetadata: (id: string) =>
    apiJson<{ jobId: string }>(`${BASE}/catalogs/${id}/refresh-metadata`, { method: "POST" }),
  refreshAllCatalogMetadata: () =>
    apiJson<{ started: number }>(`${BASE}/catalogs/refresh-metadata`, { method: "POST" }),
  listActiveCatalogRefreshes: () => apiJson<CatalogRefreshJob[]>(`${BASE}/catalogs/refresh-metadata/active`),

  listDownloads: () => apiJson<Download[]>(`${BASE}/torrents`),
  searchMovieReleases: ({ title, year, tmdbId, imdbId }: ReleaseSearchMovie, signal?: AbortSignal) => {
    const query = new URLSearchParams({ title });
    if (year != null) query.set("year", String(year));
    if (tmdbId) query.set("tmdbId", tmdbId);
    if (imdbId) query.set("imdbId", imdbId);
    return apiJson<ReleaseSearchResponse>(`${BASE}/discovery/releases?${query}`, { signal });
  },
  searchTorrents: (text: string, signal?: AbortSignal) => {
    const query = new URLSearchParams({ q: text });
    return apiJson<ReleaseSearchResponse>(`${BASE}/discovery/releases/search?${query}`, { signal });
  },
  grabRelease: (releaseId: string, catalogId: string) =>
    send(`/discovery/releases/${encodeURIComponent(releaseId)}/grab`, "POST", { catalogId }),
  getVpnStatus: () => apiJson<VpnStatus | null>(`${BASE}/vpn`),
  listVpnProfiles: () => apiJson<VpnProfiles | null>(`${BASE}/vpn/profiles`),
  // 202: the engine records the choice and switches in the background. The status it returns is still the
  // current one; the switch itself arrives over SSE (`pendingProfile`, then the new `profile`).
  selectVpnProfile: (id: string) =>
    apiJson<VpnStatus>(`${BASE}/vpn/profile`, {
      method: "PUT",
      headers: { "content-type": "application/json" },
      body: JSON.stringify({ id }),
    }),
  getDhtStatus: () => apiJson<DhtStatus | null>(`${BASE}/dht`),
  addTorrent: (input: AddTorrentInput) =>
    apiJson<Download>(`${BASE}/torrents/add`, {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify(input),
    }),
  pauseDownload: (id: string) => send(`/torrents/${id}/pause`, "POST"),
  resumeDownload: (id: string) => send(`/torrents/${id}/resume`, "POST"),
  analyzeTemporaryDownloads: () => apiJson<TemporaryDownloadRoot[]>(`${BASE}/settings/temporary-downloads/`),
  cleanTemporaryDownloads: (ids: string[]) => apiJson<{ id: string; cleaned: boolean; error: string | null }[]>(`${BASE}/settings/temporary-downloads/clean`, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ ids }) }),
  setSeedingPolicy: (id: string, keepSeeding: boolean) => send(`/torrents/${id}/seeding-policy`, "PUT", { keepSeeding }),
  stopSeeding: (id: string) => send(`/torrents/${id}/stop-seeding`, "POST"),
  removeDownload: (id: string, deleteFiles: boolean) =>
    send(`/torrents/${id}?deleteFiles=${deleteFiles}`, "DELETE"),

  // Whether the transcode-engine dependency is attached. The Media tab works without it — versions and the
  // default-version pick are database-side — so only the conversion controls key off this.
  transcodeAvailability: () => apiJson<{
    available: boolean;
    dolbyVisionConversion: boolean;
    videoPartJoining?: boolean;
    blurayImport?: boolean;
    explicitVideoSelection?: boolean;
    encoderQualityOptions?: EncoderQualityOption[] | null;
  }>(`${BASE}/transcode/availability`),
  // The language tags a track edit may carry, from the service that validates them — so the dialog cannot
  // accept a value the API then refuses.
  transcodeLanguages: () => apiJson<string[]>(`${BASE}/transcode/languages`),
  inspectBluray: (sourceId: string, playlistId?: string) => apiJson<BlurayInspection>(`${BASE}/transcode/bluray/${sourceId}${playlistId ? `?playlistId=${encodeURIComponent(playlistId)}` : ""}`),
  createBlurayMkv: (sourceId: string, selection: BluraySelection, versionName: string) => apiJson<TranscodeJob>(`${BASE}/transcode/bluray`, {
    method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify({ sourceId, selection, versionName }),
  }),
  joinVideoParts: (sourceIds: string[]) => apiJson<TranscodeJob>(`${BASE}/transcode/join`, {
    method: "POST", body: JSON.stringify({ sourceIds }), headers: { "content-type": "application/json" },
  }),

  transcodeDestinations: () => apiJson<string[]>(BASE + "/transcode/destinations"),
  downloadTranscodeExport: async (id: string) => {
    const { token } = await apiJson<{ token: string }>(BASE + "/transcode/" + encodeURIComponent(id) + "/download", { method: "POST" });
    return "/api/transcode-download/" + encodeURIComponent(id) + "?token=" + encodeURIComponent(token);
  },
  deleteTranscodeExport: (id: string) => send("/transcode/" + id + "?deleteOutput=true", "DELETE"),
  listTranscodeJobs: () => apiJson<TranscodeJob[]>(`${BASE}/transcode`),
  createTranscodeJob: (input: CreateTranscodeInput) =>
    apiJson<TranscodeJob>(`${BASE}/transcode`, {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify(input),
    }),
  // Writes a version's own tracks out as files beside it — the inverse of the merge createTranscodeJob
  // composes. The container is not touched.
  extractTracks: (input: ExtractTracksInput) =>
    apiJson<TranscodeJob>(`${BASE}/transcode/extract`, {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify(input),
    }),
  cancelTranscodeJob: (id: string) => send(`/transcode/${id}/cancel`, "POST"),
  removeTranscodeJob: (id: string) => send(`/transcode/${id}`, "DELETE"),

  listIngest: () => apiJson<IngestItem[]>(`${BASE}/ingest`),
  retryIngest: (id: string) => send(`/ingest/${id}/retry`, "POST"),
  matchIngest: (id: string, input: MatchInput) => send(`/ingest/${id}/match`, "POST", input),
  // Skip files with no matchable identity (creditless OP/EDs and other extras) so the batch proceeds
  // without them; skipped files are never imported.
  skipIngestFiles: (id: string, sourceFileIds: string[]) => send(`/ingest/${id}/skip`, "POST", { sourceFileIds }),
  // Attach files to a series as playable extras (the keep-it alternative to skipping): each file becomes
  // a non-episode video under the series' extras/ folder, titled from its classification.
  assignIngestExtras: (id: string, input: AssignExtrasInput) => send(`/ingest/${id}/extras`, "POST", input),
  // Pin (or re-pin) the target identity; clear it back to the auto-identify path with unpinIngest.
  pinIngest: (id: string, input: PinInput) => send(`/ingest/${id}/pin`, "POST", input),
  unpinIngest: (id: string) => send(`/ingest/${id}/pin`, "DELETE"),
  // Re-home an ingest parked because its title already lives in another catalog. The destination is the
  // conflict the server recorded (conflictCatalogId) — the operator only confirms it.
  retargetIngest: (id: string) => send(`/ingest/${id}/retarget`, "POST"),
  searchIngest: (id: string, input: MetadataSearchInput) =>
    apiJson<MetadataCandidate[]>(`${BASE}/ingest/${id}/search`, {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify(input),
    }),
  getSettings: () => apiJson<AppSettings>(`${BASE}/settings`),
  getIndexerSettings: () => apiJson<IndexerSettings>(`${BASE}/settings/indexers`),
  discoverIndexers: (connection: JackettConnectionInput, signal?: AbortSignal) =>
    apiJson<{ indexers: JackettIndexer[] }>(`${BASE}/settings/indexers/discover`, {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify(connection),
      signal,
    }),
  updateIndexerSettings: (input: JackettConnectionInput & Pick<IndexerSettings, "all" | "selectedIds">) =>
    apiJson<IndexerSettings>(`${BASE}/settings/indexers`, {
      method: "PUT",
      headers: { "content-type": "application/json" },
      body: JSON.stringify(input),
    }),
  updateSettings: (input: AppSettings) =>
    apiJson<AppSettings>(`${BASE}/settings`, {
      method: "PUT",
      headers: { "content-type": "application/json" },
      body: JSON.stringify(input),
    }),

  deleteIngest: (id: string) => send(`/ingest/${id}`, "DELETE"),
  deleteDoneIngest: async () =>
    (await apiJson<{ removed: number }>(`${BASE}/ingest/done`, { method: "DELETE" })).removed,

  listLibrary: ({ kind, catalogId }: ListLibraryOptions = {}) => {
    const query = new URLSearchParams();
    if (kind) query.set("kind", kind);
    if (catalogId) query.set("catalogId", catalogId);
    const queryString = query.toString();
    const suffix = queryString ? `?${queryString}` : "";
    return apiJson<LibraryItem[]>(`${BASE}/library${suffix}`);
  },
  movieWatchHistory: (id: string, offset = 0, limit = 20) =>
    apiJson<MovieWatchHistoryPage>(`${BASE}/library/${id}/watch-history?offset=${offset}&limit=${limit}`),
  relatedMovies: (id: string, section: "collection" | "similar") =>
    apiJson<RelatedMoviesPage>(`${BASE}/library/${id}/related/${section}`),
  getLibraryDetail: (id: string) => apiJson<LibraryDetail>(`${BASE}/library/${id}`),
  listEpisodes: (seriesId: string, seasonId?: string) =>
    apiJson<Episode[]>(`${BASE}/library/${seriesId}/episodes${seasonId ? `?seasonId=${seasonId}` : ""}`),
  listCollections: () => apiJson<CollectionSummary[]>(`${BASE}/library/collections`),
  getCollectionDetail: (id: string) => apiJson<CollectionDetail>(`${BASE}/library/collections/${id}`),
  listRecent: () => apiJson<LibraryItem[]>(`${BASE}/library/recent`),
  listResume: () => apiJson<LibraryRailItem[]>(`${BASE}/library/resume`),
  listNextUp: () => apiJson<LibraryRailItem[]>(`${BASE}/library/nextup`),
  dismissResume: (id: string) => apiJson<UserItemData>(`${BASE}/library/${id}/resume`, { method: "DELETE" }),
  finishWatching: (id: string) => apiJson<UserItemData>(`${BASE}/library/${id}/resume/finish`, { method: "POST" }),
  setPlayed: (id: string, played: boolean) =>
    apiJson<UserItemData>(`${BASE}/library/${id}/played`, { method: played ? "POST" : "DELETE" }),
  // Records a viewing the server never saw, at the instant the user names. Unlike setPlayed — which is
  // an idempotent statement about current state and claims no time — every call is another play, which
  // is what puts it on a day of the calendar. `watchedAt` is a UTC instant.
  logWatch: (id: string, watchedAt: string) =>
    apiJson<UserItemData>(`${BASE}/library/${id}/watches`, {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify({ watchedAt }),
    }),
  setFavorite: (id: string, favorite: boolean) =>
    apiJson<UserItemData>(`${BASE}/library/${id}/favorite`, { method: favorite ? "POST" : "DELETE" }),
  // The 1-5 star verdict on a watched work — a separate system from the favorite above, which is
  // curation. `null` clears it back to unrated, which is a different statement from one star.
  setRating: (id: string, rating: number | null) =>
    rating === null
      ? apiJson<UserItemData>(`${BASE}/library/${id}/rating`, { method: "DELETE" })
      : apiJson<UserItemData>(`${BASE}/library/${id}/rating`, {
          method: "PUT",
          headers: { "content-type": "application/json" },
          body: JSON.stringify({ rating }),
        }),
  // Without deleteUserData, an item someone favorited or watched survives as a hidden tombstone and a
  // re-download restores it with its history; deleteUserData forces the full purge.
  deleteLibraryItem: (id: string, deleteFiles: boolean, deleteUserData: boolean) =>
    send(`/library/${id}?deleteFiles=${deleteFiles}&deleteUserData=${deleteUserData}`, "DELETE"),
  // Delete one episode, or a whole season, of a series (admin); deleteFiles also erases the files. The
  // result says what the delete emptied and pruned — a removed series means the page is gone.
  deleteEpisode: (id: string, deleteFiles: boolean, deleteUserData: boolean) =>
    apiJson<ChildDeleteResult>(`${BASE}/library/episodes/${id}?deleteFiles=${deleteFiles}&deleteUserData=${deleteUserData}`, { method: "DELETE" }),
  deleteSeason: (id: string, deleteFiles: boolean, deleteUserData: boolean) =>
    apiJson<ChildDeleteResult>(`${BASE}/library/seasons/${id}?deleteFiles=${deleteFiles}&deleteUserData=${deleteUserData}`, { method: "DELETE" }),
  // Removed titles: tombstoned movies/series that keep watch history and favorites after deletion.
  listRemovedTitles: () => apiJson<RemovedTitle[]>(`${BASE}/library/removed`),
  clearRemovedFavorite: (id: string) => send(`/library/removed/${id}/favorite`, "DELETE"),
  // Separate from the favorite clear above: a deleted file does not retract a verdict on a film that
  // was watched, so a rating survives the removal until the user drops it.
  clearRemovedRating: (id: string) => send(`/library/removed/${id}/rating`, "DELETE"),
  // Permanently purges the tombstone and every trace of its history (admin).
  purgeRemovedTitle: (id: string) => send(`/library/removed/${id}`, "DELETE"),
  // Delete one sidecar — an external track file beside a library file (admin). Without deleteFile only the
  // entry goes and the file stays; merging a track into a video never removes its sidecar, so this is the
  // deliberate act that does.
  deleteExternalStream: (streamId: string, deleteFile: boolean) =>
    send(`/library/streams/${streamId}?deleteFile=${deleteFile}`, "DELETE"),

  // Delete one media source / version (admin); deleteFile also erases the file (used for transcode "replace").
  deleteMediaSource: (sourceId: string, deleteFile: boolean) =>
    send(`/library/sources/${sourceId}?deleteFile=${deleteFile}`, "DELETE"),
  // Pin the version that plays by default (pass null to clear); admin only.
  setDefaultSource: (itemId: string, sourceId: string | null) =>
    send(`/library/${itemId}/default-source`, "PUT", { sourceId }),
  // Rename a movie source's version (pass null/empty to clear); admin only. Renames the file on disk to
  // "Title (Year) - {version}.ext" and syncs the stored label.
  setSourceVersion: (sourceId: string, versionName: string | null) =>
    send(`/library/sources/${sourceId}/version`, "PUT", { versionName }),
  // The artwork this instance already holds for an item, ranked as every surface ranks it — so the first
  // entry of a role is the one on screen. Costs no provider request.
  listItemImages: (id: string) => apiJson<ItemImage[]>(`${BASE}/library/${id}/images`),
  // Pin one of those posters, overriding the language ranking for this item (pass null to hand the choice
  // back to it); admin only.
  setPreferredPoster: (id: string, tag: string | null) =>
    tag === null ? send(`/library/${id}/poster`, "DELETE") : send(`/library/${id}/poster`, "PUT", { tag }),
  refreshMetadata: (id: string) => send(`/library/${id}/refresh`, "POST"),
  refreshMedia: (id: string) => send(`/library/${id}/refresh-media`, "POST"),
  remapLibraryItem: (id: string, input: RemapInput) =>
    apiJson<{ id: string }>(`${BASE}/library/${id}/remap`, {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify(input),
    }),
  // Move a published movie/series into another type-compatible catalog; runs as a background job (progress
  // over SSE) and returns its job id.
  moveLibraryItem: (id: string, targetCatalogId: string) =>
    apiJson<{ jobId: string }>(`${BASE}/library/${id}/move`, {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify({ targetCatalogId }),
    }),
  // In-flight cross-catalog moves; seeds the Activity progress list, then kept live by RealtimeBridge over SSE.
  listActiveMoves: () => apiJson<LibraryMoveJob[]>(`${BASE}/library/move/active`),

  // Person page, keyed by the provider identity its cast members carry (CastMember.provider/providerId).
  getPerson: (provider: string, providerId: string) =>
    apiJson<Person>(`${BASE}/persons/${provider}/${providerId}`),

  // Detail preview for one provider title — held or not. `kind` is required: TMDb's movie and tv id
  // spaces overlap, so the server never guesses which one an id belongs to.
  getTitlePreview: (provider: string, providerId: string, kind: "Movie" | "Series") =>
    apiJson<TitlePreview>(`${BASE}/metadata/${provider}/${encodeURIComponent(providerId)}?kind=${kind}`),

  searchMetadata: (input: MetadataSearchInput) =>
    apiJson<MetadataCandidate[]>(`${BASE}/metadata/search`, {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify(input),
    }),

  getJellyfinCredential: () => apiJson<JellyfinCredentialStatus>(`${BASE}/jellyfin/credential`),
  createJellyfinCredential: (pin?: string) =>
    apiJson<JellyfinCredentialSecret>(`${BASE}/jellyfin/credential`, {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify({ pin: pin && pin.length > 0 ? pin : null }),
    }),
  revokeJellyfinCredential: () => send(`/jellyfin/credential`, "DELETE"),

  // Watch-history providers. Every route acts on the caller; none takes an app-user id.
  recommendations: (options?: { kind?: RecommendationKind; limit?: number }) => {
    const query = new URLSearchParams();
    if (options?.kind) query.set("kind", options.kind);
    if (options?.limit) query.set("limit", String(options.limit));
    const suffix = query.toString();
    return apiJson<RecommendationFeed>(`${BASE}/recommendations${suffix ? `?${suffix}` : ""}`);
  },
  hideRecommendation: (kind: RecommendationKind, tmdbId: string) =>
    send(`/recommendations/hide`, "POST", { kind, tmdbId }),
  unhideRecommendation: (kind: RecommendationKind, tmdbId: string) =>
    send(`/recommendations/hide?kind=${kind}&tmdbId=${encodeURIComponent(tmdbId)}`, "DELETE"),
  setRecommendationPopularityBias: (popularityBias: number) =>
    send(`/recommendations/popularity-bias`, "PUT", { popularityBias }),
  // The range is the visible grid as UTC instants; the server returns raw plays and the browser
  // groups them by its own local days.
  // The kind is applied server-side so the list and the toolbar's count answer the same question,
  // and `total` lets the dialog admit when it is showing only the most recent marks.
  watchHistoryUsers: () => apiJson<WatchHistoryUser[]>(`${BASE}/watch-history/users`),
  watchHistoryUndated: (kind?: "Movie" | "Episode", userId?: number) => {
    const query = new URLSearchParams();
    if (kind) query.set("kind", kind);
    if (userId !== undefined) query.set("userId", String(userId));
    const suffix = query.toString();
    return apiJson<WatchHistoryUndatedPage>(
      `${BASE}/watch-history/calendar/undated${suffix ? `?${suffix}` : ""}`,
    );
  },
  watchHistoryCalendar: (from: string, toExclusive: string, userId?: number) =>
    apiJson<WatchHistoryCalendarResponse>(
      `${BASE}/watch-history/calendar?from=${encodeURIComponent(from)}&toExclusive=${encodeURIComponent(toExclusive)}${userId !== undefined ? `&userId=${userId}` : ""}`,
    ),
  // Delete one of the caller's recorded plays; an unknown or foreign entry returns 404.
  deleteWatchHistoryEntry: (entryId: string) =>
    send(`/watch-history/entries/${entryId}`, "DELETE"),
  // Sets when a play happened: a mark that was never timed takes its instant, and one recorded at the
  // wrong time is moved to the right one. The entry is stamped either way, so the count doesn't move.
  setWatchHistoryEntryTime: (entryId: string, watchedAt: string) =>
    send(`/watch-history/entries/${entryId}`, "PATCH", { watchedAt }),
};

export interface TemporaryDownloadRoot {
  id: string | null;
  catalogId: string;
  catalog: string;
  path: string;
  bytes: number | null;
  state: string;
  canClean: boolean;
}

export interface BlurayTrack {
  id: number; type: string; codec: string; language: string | null; title: string | null;
  default: boolean; forced: boolean; pixelDimensions: string | null; channels: number | null; dolbyVision: string | null;
}
export interface BlurayPlaylist {
  id: string; durationSeconds: number; chapters: number; clips: string[]; tracks: BlurayTrack[]; error: string | null;
}
export interface BlurayInspection { revision: string; sizeBytes: number; playlists: BlurayPlaylist[] }
export interface BlurayTrackSelection { id: number; language: string | null; title: string | null; default: boolean; forced: boolean }
export interface BluraySelection {
  revision: string; playlistId: string; videoTrackId: number; audio: BlurayTrackSelection[]; subtitles: BlurayTrackSelection[];
}
export function isBluraySource(source: LibraryMediaSource): boolean {
  return source.sourceKind === "Bluray" || source.container.toLowerCase() === "bdmv";
}
