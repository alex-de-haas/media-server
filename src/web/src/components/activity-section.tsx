"use client";
import { ManagementJobLink } from "@/components/management-job-link";

import { useMemo, useState, type ReactElement, type ReactNode } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { AlertTriangle, ArrowDown, ArrowLeftRight, ArrowUp, Check, ChevronDown, type LucideIcon, Pause, Play, RotateCw, SearchCheck, Square, Target, ToggleLeft, ToggleRight, Trash2, Wand2 } from "lucide-react";
import { toast } from "@/lib/toast";
import { mediaServer, type Catalog, type DhtStatus, type Download, type IngestItem, type IngestSourceFile, type LibraryMoveJob, type TranscodeJob, type VpnStatus } from "@/lib/media-server";
import { formatBytes, formatEta, formatPercent, formatSpeed, formatTimeAgo } from "@/lib/format";
import { transferredBytes } from "@/lib/downloads";
import { displayIngestPath, ingestMatchLabel, ingestTitle } from "@/lib/ingest-identity";
import { dhtKind, dhtLabel, dhtTooltip } from "@/lib/dht";
import { vpnKind, vpnLabel, vpnTooltip } from "@/lib/vpn";
import { errorMessage } from "@/lib/ui";
import { cn } from "@/lib/utils";
import { useSession } from "@/components/app-shell";
import {
  AlertDialog,
  AlertDialogAction,
  AlertDialogCancel,
  AlertDialogContent,
  AlertDialogDescription,
  AlertDialogFooter,
  AlertDialogHeader,
  AlertDialogTitle,
} from "@/components/ui/alert-dialog";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardAction, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuSeparator, DropdownMenuTrigger } from "@/components/ui/dropdown-menu";
import { Tabs, TabsContent, TabsList, TabsTrigger } from "@/components/ui/tabs";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";
import { ActivityCard, ActivityCardHeader, ActivityProgress, ActivityQueued, ActivityStats, IconAction } from "@/components/activity-card";
import { EmptyState, ErrorState, Loading } from "@/components/states";
import { IngestStepper, type StepActivity } from "@/components/ingest-stepper";
import { IngestReviewDialog } from "@/components/ingest-review-dialog";
import { IngestPinDialog } from "@/components/ingest-pin-dialog";
import { AddTorrentDialog } from "@/components/add-torrent-dialog";
import { TorrentSearch } from "@/components/release-search";
import { TranscodeJobRow, isTranscodeActive } from "@/components/transcode";

// Download states where the torrent is no longer actively transferring (content is on disk).
const DOWNLOAD_DONE_STATES = ["Completed", "Seeding", "StoppedSeeding"];

type TabKey = "active" | "done";

// The per-item category drives row rendering (stepper vs seeding controls); the Active tab groups the
// first two so seeding items live alongside everything still in flight.
type Category = "active" | "seeding" | "done";

const TABS: { key: TabKey; label: string }[] = [
  { key: "active", label: "Active" },
  { key: "done", label: "Done" },
];

const EMPTY: Record<TabKey, string> = {
  active: "Nothing in the pipeline right now.",
  done: "No completed items yet.",
};

function isDownloadPaused(download: Download): boolean {
  return /paus/i.test(download.engineState ?? download.state);
}

// Published imports remain Active while their torrent retains originals or cleanup is pending.
function categoryOf(item: IngestItem, download: Download | undefined): Category {
  if (item.status === "Done" && download) return "seeding";
  if (item.status !== "Done") return "active";
  return "done";
}

// Which tab an item shows under: Active groups in-flight + seeding; Done is published.
function tabOf(item: IngestItem, download: Download | undefined): TabKey {
  return categoryOf(item, download) === "done" ? "done" : "active";
}

export function ActivitySection() {
  const { role } = useSession();
  const queryClient = useQueryClient();
  const [tab, setTab] = useState<TabKey>("active");
  const [clearOpen, setClearOpen] = useState(false);
  // Realtime is pushed over SSE (see RealtimeBridge); these slow intervals are only a reconnect fallback.
  const ingest = useQuery({ queryKey: ["ingest"], queryFn: mediaServer.listIngest, refetchInterval: 30000 });
  const catalogs = useQuery({ queryKey: ["catalogs"], queryFn: mediaServer.listCatalogs });
  // Torrent progress/state uses SSE. Placement byte progress is persisted separately, so poll faster
  // only while an import is actively copying; otherwise keep the slow reconnect fallback.
  const copyingIds = new Set(ingest.data?.filter((item) => item.status === "Running" && (item.stage === "Organize" || item.stage === "Probe")).map((item) => item.downloadId));
  const downloads = useQuery({ queryKey: ["downloads"], queryFn: mediaServer.listDownloads, refetchInterval: (query) => query.state.data?.some((download) => download.keepSeeding && !download.stopRequested && copyingIds.has(download.id)) ? 2000 : 30000 });
  // Engine-wide VPN tunnel status (null when downloading is in-process). Pushed over SSE; slow interval is a fallback.
  const vpn = useQuery({ queryKey: ["vpn"], queryFn: mediaServer.getVpnStatus, refetchInterval: 30000 });
  const dht = useQuery({ queryKey: ["dht"], queryFn: mediaServer.getDhtStatus, refetchInterval: 30000 });
  // In-flight cross-catalog moves. Seeded here, then kept live by RealtimeBridge over SSE (progress per byte).
  // Only admins can move (and read the admin-only active list), so don't fire the request for other roles.
  const moves = useQuery({
    queryKey: ["library-move-jobs"],
    queryFn: mediaServer.listActiveMoves,
    enabled: role === "admin",
  });
  // Conversions (re-encodes). Admin-only like the /api/transcode surface; not pushed over SSE, so poll while
  // any job is still running (idle otherwise). Active ones group under the Active tab, finished ones under Done.
  const transcodes = useQuery({
    queryKey: ["transcode-jobs"],
    queryFn: mediaServer.listTranscodeJobs,
    enabled: role === "admin",
    refetchInterval: (query) => ((query.state.data as TranscodeJob[] | undefined)?.some(isTranscodeActive) ? 2000 : false),
  });
  // Only "down" when there's a VPN to report and it's disconnected — the engine pauses transfers behind the
  // killswitch, so the cards show "Paused — VPN down" rather than a stalled 0 B/s.
  const vpnDown = vpn.data != null && !vpn.data.connected;

  const catalogsById = useMemo(
    () => new Map((catalogs.data ?? []).map((catalog) => [catalog.id, catalog])),
    [catalogs.data],
  );
  const downloadsById = useMemo(
    () => new Map((downloads.data ?? []).map((download) => [download.id, download])),
    [downloads.data],
  );

  const downloadFor = (item: IngestItem) => (item.downloadId ? downloadsById.get(item.downloadId) : undefined);

  // Ingest tallies — the done count feeds the "Delete all" gate/dialog alongside finished conversions.
  const counts = useMemo(() => {
    const tally: Record<TabKey, number> = { active: 0, done: 0 };
    for (const item of ingest.data ?? []) {
      tally[tabOf(item, item.downloadId ? downloadsById.get(item.downloadId) : undefined)] += 1;
    }
    return tally;
  }, [ingest.data, downloadsById]);

  const moveList = moves.data ?? [];
  const activeTranscodes = useMemo(() => (transcodes.data ?? []).filter(isTranscodeActive), [transcodes.data]);
  const doneTranscodes = useMemo(() => (transcodes.data ?? []).filter((job) => !isTranscodeActive(job)), [transcodes.data]);

  // Everything the Done tab shows: published tracking rows (ingest) plus finished conversions.
  const doneCount = counts.done + doneTranscodes.length;

  // "Delete all" on the Done tab clears both of those groups in one action — dropping only the ingest rows
  // (as it used to) left every finished conversion card behind. The ingest bulk delete always fires (even if
  // the ingest list hasn't loaded, so completed rows can't be stranded server-side); each finished conversion
  // is dismissed like its per-card trash button (the encoded file already lives in the library and is left
  // untouched). A dismiss that fails is tolerated per-job so the rest still go through, and the caches are
  // invalidated in onSettled so the UI reconciles whether the action succeeds, partly fails, or errors.
  // Library files always stay put.
  const clearDone = useMutation({
    mutationFn: async () => {
      const [removedIngest, dismissed] = await Promise.all([
        mediaServer.deleteDoneIngest(),
        Promise.all(
          doneTranscodes.map((job) => mediaServer.removeTranscodeJob(job.id).then(() => true).catch(() => false)),
        ),
      ]);
      const removedConversions = dismissed.filter(Boolean).length;
      return { removed: removedIngest + removedConversions, failed: dismissed.length - removedConversions };
    },
    onSuccess: ({ removed, failed }) => {
      if (failed > 0) {
        toast.error(`Removed ${removed} item${removed === 1 ? "" : "s"}, but ${failed} conversion${failed === 1 ? "" : "s"} couldn’t be dismissed`);
        return;
      }
      toast.success(removed > 0 ? `Removed ${removed} item${removed === 1 ? "" : "s"}` : "Nothing to remove");
    },
    onError: (error) => toast.error("Couldn’t delete completed items", { description: errorMessage(error) }),
    onSettled: () => {
      queryClient.invalidateQueries({ queryKey: ["ingest"] });
      queryClient.invalidateQueries({ queryKey: ["downloads"] });
      queryClient.invalidateQueries({ queryKey: ["transcode-jobs"] });
    },
  });

  // Tab badges cover every category the tab shows, not just ingest: Active also holds moves + running
  // conversions; Done also holds finished conversions.
  const badgeCounts: Record<TabKey, number> = {
    active: counts.active + moveList.length + activeTranscodes.length,
    done: doneCount,
  };

  // The published-library history (ingest) filtered to one tab, with the download group header when other
  // categories share the tab. Loading/error/empty handled here so the extra groups can render alongside.
  const renderIngest = (key: TabKey, hasOtherGroups: boolean): ReactNode => {
    if (ingest.isPending) return hasOtherGroups ? null : <Loading />;
    if (ingest.isError) return <ErrorState onRetry={() => void ingest.refetch()} />;
    const all = ingest.data ?? [];
    if (all.length === 0) {
      return hasOtherGroups ? null : <EmptyState>Nothing here yet. Add a torrent to get started.</EmptyState>;
    }
    const visible = all.filter((item) => tabOf(item, downloadFor(item)) === key);
    if (visible.length === 0) {
      return hasOtherGroups ? null : <p className="text-muted-foreground text-sm">{EMPTY[key]}</p>;
    }
    const rows = visible.map((item) => (
      <IngestRow key={item.id} item={item} catalog={catalogsById.get(item.catalogId)} download={downloadFor(item)} vpnDown={vpnDown} />
    ));
    // A lone downloads list keeps today's headerless look; a header appears only to separate it from siblings.
    return key === "active" && hasOtherGroups ? (
      <ActivityGroup icon={ArrowDown} label="Downloads">
        {rows}
      </ActivityGroup>
    ) : (
      <div className="flex flex-col gap-3">{rows}</div>
    );
  };

  return (
    <Card>
      <CardHeader>
        <CardTitle>Activity</CardTitle>
        <CardDescription>Downloads, catalog moves, and conversions in your library.</CardDescription>
        <CardAction>
          <div className="flex flex-wrap items-center justify-end gap-2">
            <ThroughputBadge downloads={downloads.data ?? []} vpnDown={vpnDown} />
            <VpnBadge status={vpn.data ?? null} canSwitch={role === "admin"} />
            <DhtBadge status={dht.data ?? null} />
            <TorrentSearch />
            <AddTorrentDialog />
          </div>
        </CardAction>
      </CardHeader>
      <CardContent className="text-sm">
        <Tabs value={tab} onValueChange={(value) => setTab(value as TabKey)}>
          <div className="flex items-center justify-between border-b">
            <TabsList variant="line">
              {TABS.map(({ key, label }) => (
                <TabsTrigger key={key} value={key}>
                  {label}
                  {badgeCounts[key] > 0 && <span className="text-muted-foreground text-xs">{badgeCounts[key]}</span>}
                </TabsTrigger>
              ))}
            </TabsList>
            {tab === "done" && role === "admin" && doneCount > 0 && (
              <Button
                type="button"
                variant="ghost"
                size="sm"
                className="text-muted-foreground hover:text-destructive"
                onClick={() => setClearOpen(true)}
              >
                <Trash2 />
                Delete all
              </Button>
            )}
          </div>

          <TabsContent value="active" className="flex flex-col gap-4 pt-3">
            {moveList.length > 0 && (
              <ActivityGroup icon={ArrowLeftRight} label="Moving to another catalog">
                {/* The one that's copying first, queued ones below it. */}
                {moveList
                  .slice()
                  .sort((a, b) => Number(a.queued ?? false) - Number(b.queued ?? false))
                  .map((move) => (
                    <MoveProgressRow key={move.jobId} move={move} />
                  ))}
              </ActivityGroup>
            )}
            {activeTranscodes.length > 0 && (
              <ActivityGroup icon={Wand2} label="Converting">
                {activeTranscodes.map((job) => (
                  <TranscodeJobRow key={job.id} job={job} />
                ))}
              </ActivityGroup>
            )}
            {renderIngest("active", moveList.length > 0 || activeTranscodes.length > 0)}
          </TabsContent>

          <TabsContent value="done" className="flex flex-col gap-4 pt-3">
            {doneTranscodes.length > 0 && (
              <ActivityGroup icon={Wand2} label="Conversions">
                {doneTranscodes.map((job) => (
                  <TranscodeJobRow key={job.id} job={job} />
                ))}
              </ActivityGroup>
            )}
            {renderIngest("done", doneTranscodes.length > 0)}
          </TabsContent>
        </Tabs>
      </CardContent>

      <ClearDoneDialog
        open={clearOpen}
        onOpenChange={setClearOpen}
        count={doneCount}
        onConfirm={() => {
          clearDone.mutate();
          setClearOpen(false);
        }}
      />
    </Card>
  );
}

// Aggregate transfer rate across every torrent, shown in the Activity header: ↓ is the combined download
// speed, ↑ the combined upload (active downloads + anything still seeding). Hidden when idle, and while the
// VPN is down (the engine pauses transfers behind the killswitch, so the rates would just read 0).
function ThroughputBadge({ downloads, vpnDown }: { downloads: Download[]; vpnDown: boolean }) {
  if (vpnDown) {
    return null;
  }

  const downloadRate = downloads.reduce((total, download) => total + (download.downloadRateBytesPerSecond ?? 0), 0);
  const uploadRate = downloads.reduce((total, download) => total + (download.uploadRateBytesPerSecond ?? 0), 0);
  if (downloadRate <= 0 && uploadRate <= 0) {
    return null;
  }

  return (
    <Tooltip>
      <TooltipTrigger
        render={
          <Badge variant="secondary" tabIndex={0} className="gap-2 font-mono tabular-nums">
            <span className="inline-flex items-center gap-1">
              <ArrowDown className="size-3" aria-hidden />
              {formatSpeed(downloadRate)}
            </span>
            <span className="inline-flex items-center gap-1">
              <ArrowUp className="size-3" aria-hidden />
              {formatSpeed(uploadRate)}
            </span>
          </Badge>
        }
      />
      <TooltipContent>Total throughput — ↓ downloading, ↑ uploading / seeding.</TooltipContent>
    </Tooltip>
  );
}

// Engine-wide VPN indicator shown in the Activity header. The tunnel is shared by every download, so it
// belongs here rather than on each card. Hidden entirely when there's no VPN to report (downloading
// disabled). For an admin the pill is also the profile picker (`VpnProfileMenu`); a user gets the tooltip.
function VpnBadge({ status, canSwitch }: { status: VpnStatus | null; canSwitch: boolean }) {
  if (!status) return null;

  const kind = vpnKind(status);
  const Pill = canSwitch ? "button" : "span";
  const pill = (
    <Pill
      type={canSwitch ? "button" : undefined}
      tabIndex={0}
      aria-label={vpnTooltip(status)}
      className={cn(
        "inline-flex items-center gap-1.5 rounded-full border px-2 py-0.5 text-xs font-medium outline-none focus-visible:ring-2 focus-visible:ring-ring",
        kind === "up" && "border-emerald-500/30 text-emerald-600 dark:text-emerald-400",
        kind === "down" && "border-destructive/30 text-destructive",
        kind === "switching" && "border-amber-500/30 text-amber-600 dark:text-amber-500",
        canSwitch && "cursor-pointer",
      )}
    >
      <span
        className={cn(
          "size-1.5 rounded-full",
          kind === "up" && "bg-emerald-500",
          kind === "down" && "bg-destructive",
          kind === "switching" && "animate-pulse bg-amber-500",
        )}
      />
      {vpnLabel(status)}
      {canSwitch && <ChevronDown className="size-3 opacity-70" aria-hidden />}
    </Pill>
  );

  if (!canSwitch) {
    return (
      <Tooltip>
        <TooltipTrigger render={pill} />
        <TooltipContent>{vpnTooltip(status)}</TooltipContent>
      </Tooltip>
    );
  }

  return <VpnProfileMenu status={status} trigger={pill} />;
}

// The profile picker behind the VPN pill. The engine keeps a folder of OpenVPN profiles and runs one of them;
// this lists them with the active one checked and asks the engine to switch. The engine only records the
// choice (202) and switches in the background — the pill shows the switch through `vpnStatusChanged`
// (`pendingProfile` → amber "switching", then the new `profile`), so nothing here waits on it.
function VpnProfileMenu({ status, trigger }: { status: VpnStatus; trigger: ReactElement }) {
  const [open, setOpen] = useState(false);
  const queryClient = useQueryClient();
  // Listed only while the menu is open, and fresh each time: the operator can drop a profile file into the
  // engine's folder at any moment, and the engine lists that folder live.
  const profiles = useQuery({
    queryKey: ["vpn-profiles"],
    queryFn: mediaServer.listVpnProfiles,
    enabled: open,
    staleTime: 0,
  });
  const select = useMutation({
    mutationFn: (id: string) => mediaServer.selectVpnProfile(id),
    onSuccess: (_status, id) => {
      toast(`Switching the VPN to ${id}…`);
      queryClient.invalidateQueries({ queryKey: ["vpn"] });
    },
    onError: (error) => toast.error(errorMessage(error)),
  });

  // What runs right now comes from the live status; the list's own `active` only backs it up.
  const active = status.profile ?? profiles.data?.active ?? null;
  const switching = status.pendingProfile != null || select.isPending;

  return (
    <DropdownMenu open={open} onOpenChange={setOpen}>
      <DropdownMenuTrigger render={trigger} />
      <DropdownMenuContent className="min-w-60">
        <div className="max-w-72 px-2 py-1.5 text-xs text-muted-foreground">{vpnTooltip(status)}</div>
        <DropdownMenuSeparator />
        {profiles.isPending ? (
          <div className="px-2 py-1.5 text-sm text-muted-foreground">Loading profiles…</div>
        ) : profiles.isError ? (
          <div className="max-w-72 px-2 py-1.5 text-sm text-destructive">{errorMessage(profiles.error)}</div>
        ) : !profiles.data || profiles.data.profiles.length === 0 ? (
          <div className="max-w-72 px-2 py-1.5 text-sm text-muted-foreground">
            No VPN profiles to choose from — the engine&apos;s profiles folder is empty, or it predates profile
            switching (torrent-engine 0.8.0).
          </div>
        ) : (
          profiles.data.profiles.map((profile) => (
            <DropdownMenuItem
              key={profile.id}
              disabled={switching || profile.id === active}
              onClick={() => select.mutate(profile.id)}
            >
              <Check className={cn("size-4", profile.id === active ? "opacity-100" : "opacity-0")} aria-hidden />
              <span className="flex flex-col">
                <span>{profile.id}</span>
                {profile.remote && <span className="text-xs text-muted-foreground">{profile.remote}</span>}
              </span>
            </DropdownMenuItem>
          ))
        )}
      </DropdownMenuContent>
    </DropdownMenu>
  );
}

// Engine-wide DHT indicator, next to the VPN one and for the same reason: peer discovery is shared by
// every download. What each state means — and when the badge hides itself — lives in `@/lib/dht`.
function DhtBadge({ status }: { status: DhtStatus | null }) {
  const kind = dhtKind(status);
  if (!status || !kind) return null;

  const tooltip = dhtTooltip(status, kind);
  const warn = kind === "broken" || kind === "starting";

  return (
    <Tooltip>
      <TooltipTrigger
        render={
          <span
            tabIndex={0}
            aria-label={tooltip}
            className={cn(
              "inline-flex items-center gap-1.5 rounded-full border px-2 py-0.5 text-xs font-medium outline-none focus-visible:ring-2 focus-visible:ring-ring",
              kind === "ready" && "border-emerald-500/30 text-emerald-600 dark:text-emerald-400",
              warn && "border-amber-500/30 text-amber-600 dark:text-amber-500",
              kind === "off" && "border-border text-muted-foreground",
            )}
          >
            <span
              className={cn(
                "size-1.5 rounded-full",
                kind === "ready" && "bg-emerald-500",
                warn && "bg-amber-500",
                kind === "off" && "bg-muted-foreground",
              )}
            />
            {dhtLabel(status, kind)}
          </span>
        }
      />
      <TooltipContent>{tooltip}</TooltipContent>
    </Tooltip>
  );
}

// The Download step maps to a torrent; reflect its live transfer/pause state on that step so the stepper
// shows a spinner while downloading and a pause glyph when paused. Other stages fall back to the coarse
// ingest `status` inside the stepper itself.
function downloadActivity(item: IngestItem, download: Download | undefined, vpnDown: boolean): StepActivity | undefined {
  if (item.stage !== "Download" || !download) return undefined;
  if (vpnDown || isDownloadPaused(download)) return "paused";
  if (!DOWNLOAD_DONE_STATES.includes(download.state)) return "running";
  return undefined;
}

// A human explanation of why an item sits where it does — especially the "Pending with no error" states
// that otherwise look identical and inert. Mirrors the pipeline stage semantics on the server.
function stateHint(item: IngestItem): string | null {
  if (item.status !== "Pending") return null;
  if (item.lastError) return null; // surfaced through the warning icon instead.
  // The progress bar and the stepper's pause glyph already convey the Download stage; no text needed.
  if (item.stage === "Download") return null;
  if (item.sourceFiles.length === 0) return "Waiting for the torrent's file list — no files received yet.";
  return "Queued, waiting to be processed.";
}

// The amber warning tooltip text for items that need attention, or null when the item is healthy.
function warningText(item: IngestItem): string | null {
  if (item.status === "NeedsReview") return "Needs a metadata match — resolve it to continue.";
  if (item.status === "Failed") return item.lastError ?? "This item failed. Retry to run it again.";
  return null;
}

function IngestRow({
  item,
  catalog,
  download,
  vpnDown,
}: {
  item: IngestItem;
  catalog: Catalog | undefined;
  download: Download | undefined;
  vpnDown: boolean;
}) {
  const { role } = useSession();
  const queryClient = useQueryClient();
  const invalidate = () => {
    queryClient.invalidateQueries({ queryKey: ["ingest"] });
    queryClient.invalidateQueries({ queryKey: ["downloads"] });
  };
  const onError = (action: string) => (error: unknown) => toast.error(`Couldn’t ${action}`, { description: errorMessage(error) });

  // Pause/resume return before the engine actually flips the download state, so the mutation's own
  // isPending clears too early — the button re-enables before anything visibly changes and an impatient
  // second click double-fires. Track the intended state and keep the control pending (spinner, disabled)
  // until the polled download state reflects it (or the request errors).
  const [transferIntent, setTransferIntent] = useState<"pause" | "resume" | null>(null);

  const retry = useMutation({
    mutationFn: () => mediaServer.retryIngest(item.id),
    onSuccess: () => {
      invalidate();
      toast.success("Retry queued");
    },
    onError: onError("retry"),
  });
  const pause = useMutation({
    mutationFn: (id: string) => mediaServer.pauseDownload(id),
    onSuccess: invalidate,
    onError: (error) => {
      setTransferIntent(null);
      onError("pause download")(error);
    },
  });
  const resume = useMutation({
    mutationFn: (id: string) => mediaServer.resumeDownload(id),
    onSuccess: invalidate,
    onError: (error) => {
      setTransferIntent(null);
      onError("resume download")(error);
    },
  });
  const seedingPolicy = useMutation({
    mutationFn: (keep: boolean) => mediaServer.setSeedingPolicy(download!.id, keep),
    onSettled: () => Promise.all([
      queryClient.invalidateQueries({ queryKey: ["ingest"] }),
      queryClient.invalidateQueries({ queryKey: ["downloads"] }),
    ]),
    onError: onError("change seeding policy"),
  });
  const stopSeeding = useMutation({
    mutationFn: (id: string) => mediaServer.stopSeeding(id),
    onSuccess: () => {
      invalidate();
      toast.success("Stopped seeding");
    },
    onError: onError("stop seeding"),
  });
  // One backend action: deleting the ingest cancels any in-flight download and clears its .incoming/
  // staging (engine resume cache included); a published item's library file is left untouched.
  const remove = useMutation({
    mutationFn: () => mediaServer.deleteIngest(item.id),
    onSuccess: () => {
      invalidate();
      toast.success("Removed");
    },
    onError: onError("remove item"),
  });

  const [reviewOpen, setReviewOpen] = useState(false);
  const [pinOpen, setPinOpen] = useState(false);
  const [confirmOpen, setConfirmOpen] = useState(false);

  // Derived (no state write needed): pause/resume return before the engine flips the state, so show the
  // control as pending from the click until the polled download catches up to the intent. transferIntent is
  // cleared by the next click or on error; a satisfied intent simply stops being "pending" here.
  const transferPending =
    transferIntent !== null && download
      ? transferIntent === "pause"
        ? !isDownloadPaused(download)
        : isDownloadPaused(download)
      : false;

  const togglePause = () => {
    if (!download) return;
    if (isDownloadPaused(download)) {
      setTransferIntent("resume");
      resume.mutate(download.id);
    } else {
      setTransferIntent("pause");
      pause.mutate(download.id);
    }
  };

  const category = categoryOf(item, download);
  const isEpisodic = catalog?.type === "Series" || catalog?.type === "Anime";
  const identifyDone = item.stagesCompleted.includes("identify");
  // A pin can be set/changed until Identify has run — while downloading, waiting, queued, or parked at
  // NeedsReview (pinning the whole series/movie resolves a multi-file pack in one step; the backend re-drives
  // it). A Failed/Done item is out of scope. NeedsReview also keeps the richer per-file "Resolve match".
  const canPin = category !== "done" && item.status !== "Failed" && !identifyDone;
  // A movie download carrying several videos is a pack of different films far more often than several cuts
  // of one, and its file list is already known — so the identity action opens the per-file matching dialog
  // instead of the single-movie pin (which would import every video as a version of one film). The same
  // dialog handles the "several cuts" case: put those files in one group. Series packs keep the pin — there
  // the show is the identity and each file still resolves to its own episode.
  // Keyed on the catalog being known to be a Movie one, not merely "not episodic": while the catalogs
  // query is still loading `catalog` is undefined, and treating that as a movie would route a series pack
  // to the per-movie dialog for the first render.
  const canPreMatch =
    canPin && catalog?.type === "Movie" && item.sourceFiles.filter((file) => file.companionKind == null).length > 1;

  // One identity action, never two: "what is this?" is a single question, so the row offers a single
  // control and picks the surface that can answer it here.
  //   parked      → the matching dialog, which is strictly richer than a pin (per-file decisions, skip,
  //                 extras) and is the action the item is waiting for;
  //   movie pack  → the same dialog, ahead of the download (a pin would collapse it to one movie);
  //   otherwise   → the single-identity pin, the only option when no file list exists yet (a magnet whose
  //                 metadata hasn't arrived) and the right one for a series pack, where the pin is the
  //                 show and identify still derives each episode from its file name.
  const identityAction = !canPin
    ? null
    : item.status === "NeedsReview"
      ? { label: "Resolve match", dialog: "match" as const, parked: true }
      : canPreMatch
        ? { label: "Set titles", dialog: "match" as const, parked: false }
        : {
            label: item.targetTitle
              ? isEpisodic
                ? "Change series"
                : "Change title"
              : isEpisodic
                ? "Set series"
                : "Set title",
            dialog: "pin" as const,
            parked: false,
          };
  // Show the "pinned" marker only while it still governs an upcoming identify (not after publish).
  const matchLabel = ingestMatchLabel(item);
  const pinned = !matchLabel && item.targetTitle != null && item.status !== "Done" && !identifyDone;
  const title = ingestTitle(item);
  const age = formatTimeAgo(item.createdAt);
  const hint = stateHint(item);
  // The stepper's pause glyph already shows the transfer is stopped; the tunnel being down is the
  // non-obvious, actionable part, so surface it through the amber warning icon like a Failed/NeedsReview
  // item rather than as a body line. (Guarded to Pending so a Failed/NeedsReview warning still wins.)
  const vpnPaused = vpnDown && item.stage === "Download" && item.status === "Pending" && !item.lastError;
  const warning = download?.retentionError ?? warningText(item) ?? (vpnPaused ? "VPN is down — transfer paused." : null);
  const published = item.status === "Done" && item.mediaItemId != null;

  const meta = [catalog?.name, age && `added ${age}`, item.attemptCount > 0 && `attempt ${item.attemptCount}/5`]
    .filter(Boolean)
    .join(" · ");
  const showFiles = category === "active" && item.status !== "NeedsReview" && item.sourceFiles.length > 0;

  const transferring = download !== undefined && download.completedAt == null && !download.stopRequested && !DOWNLOAD_DONE_STATES.includes(download.state);

  return (
    <ActivityCard>
      {category !== "done" && (
        <IngestStepper
          stage={item.stage}
          stagesCompleted={item.stagesCompleted}
          status={item.status}
          activity={downloadActivity(item, download, vpnDown)}
        />
      )}

      <ActivityCardHeader
        title={title}
        titleAttr={title}
        markers={
          <>
            {matchLabel && (
              <Tooltip>
                <TooltipTrigger
                  render={
                    <span
                      tabIndex={0}
                      aria-label={matchLabel}
                      className="text-primary shrink-0 rounded-sm outline-none focus-visible:ring-2 focus-visible:ring-ring"
                    >
                      <SearchCheck className="size-3.5" />
                    </span>
                  }
                />
                <TooltipContent>{matchLabel}.</TooltipContent>
              </Tooltip>
            )}
            {pinned && (
              <Tooltip>
                <TooltipTrigger
                  render={
                    <span
                      tabIndex={0}
                      aria-label="Pinned identity"
                      className="text-primary shrink-0 rounded-sm outline-none focus-visible:ring-2 focus-visible:ring-ring"
                    >
                      <Target className="size-3.5" />
                    </span>
                  }
                />
                <TooltipContent>Pinned — Identify will match this exact {isEpisodic ? "series" : "title"}.</TooltipContent>
              </Tooltip>
            )}
            {category === "seeding" && <Badge variant="secondary">{download?.stopRequested ? "Cleanup pending" : published ? (download?.state === "Error" ? "In library / Seeding error" : "In library / Seeding") : "Seeding"}</Badge>}
            {warning && (
              <Tooltip>
                <TooltipTrigger
                  render={
                    <button
                      type="button"
                      aria-label="Details"
                      className="text-amber-500 shrink-0 rounded-sm outline-none focus-visible:ring-2 focus-visible:ring-ring"
                    >
                      <AlertTriangle className="size-4" />
                    </button>
                  }
                />
                <TooltipContent>{warning}</TooltipContent>
              </Tooltip>
            )}
          </>
        }
        meta={
          (meta || showFiles) && (
            <>
              {meta}
              {showFiles && (
                <>
                  {meta && " · "}
                  <FilesTooltip files={item.sourceFiles} />
                </>
              )}
            </>
          )
        }
        note={category === "active" && hint ? hint : undefined}
        /* One icon row, right of the title: only the actions that apply to the item's current step/state. */
        actions={
          <>
            {/* No manual pause/resume while the VPN is down — the engine gates transfers and a resume can't
                succeed under the killswitch. */}
            {transferring && download && !vpnDown && (
              transferPending ? (
                <IconAction label={transferIntent === "pause" ? "Pausing…" : "Resuming…"} icon={<Pause />} pending onClick={() => {}} />
              ) : isDownloadPaused(download) ? (
                <IconAction label="Resume" icon={<Play />} onClick={togglePause} />
              ) : (
                <IconAction label="Pause" icon={<Pause />} onClick={togglePause} />
              )
            )}
            {download && !published && !download.stopRequested && (
              <Tooltip>
                <TooltipTrigger
                  render={
                    <Button
                      variant="ghost"
                      size="icon-sm"
                      aria-label="Keep seeding after download"
                      aria-pressed={download.keepSeeding}
                      aria-busy={seedingPolicy.isPending}
                      disabled={download.placementStarted || seedingPolicy.isPending}
                      className={download.keepSeeding ? "text-emerald-600 hover:text-emerald-700 dark:text-emerald-400" : "text-muted-foreground"}
                      onClick={() => seedingPolicy.mutate(!download.keepSeeding)}
                    >
                      {download.keepSeeding ? <ToggleRight /> : <ToggleLeft />}
                    </Button>
                  }
                />
                <TooltipContent>
                  {download.keepSeeding ? "Seeding after download: on." : "Seeding after download: off."}{" "}
                  {download.placementStarted
                    ? "Cannot change after file placement starts."
                    : seedingPolicy.isPending
                      ? "Saving…"
                      : download.keepSeeding ? "Click to turn off." : "Click to turn on."}
                </TooltipContent>
              </Tooltip>
            )}
            {download && !transferring && item.status !== "AwaitingSpace" && (
              <IconAction label={download.stopRequested ? "Retry cleanup" : published ? "Stop seeding and remove originals" : "Stop seeding and continue"} icon={<Square />} pending={stopSeeding.isPending} onClick={() => stopSeeding.mutate(download.id)} />
            )}
            {identityAction && (
              <IconAction
                label={identityAction.label}
                icon={identityAction.parked ? <SearchCheck /> : <Target />}
                onClick={() => (identityAction.dialog === "match" ? setReviewOpen(true) : setPinOpen(true))}
              />
            )}
            {(item.status === "Failed" || (item.status === "NeedsReview" && role === "admin")) && (
              <IconAction label="Retry" icon={<RotateCw />} pending={retry.isPending} onClick={() => retry.mutate()} />
            )}
            {role === "admin" && !(published && download) && item.status !== "AwaitingSpace" && (
              <IconAction label="Remove" icon={<Trash2 />} destructive pending={remove.isPending} onClick={() => setConfirmOpen(true)} />
            )}
          </>
        }
      />

      {download?.retentionError && <p role="alert" className="text-sm text-amber-600">{download.retentionError}</p>}
      {item.status === "AwaitingSpace" && download && (
        <div role="alert" className="flex flex-col gap-2 text-sm">
          <p className="text-amber-600">{item.lastError}</p>
          <div className="flex flex-wrap gap-2">
            <Button size="sm" variant="outline" disabled={retry.isPending || stopSeeding.isPending} onClick={() => retry.mutate()}>Retry</Button>
            <Button size="sm" variant="outline" disabled={retry.isPending || stopSeeding.isPending} onClick={() => stopSeeding.mutate(download.id)}>Stop seeding and continue</Button>
          </div>
        </div>
      )}
      {item.stage === "Organize" && item.status === "Running" && download?.keepSeeding && (
        <ActivityStats>Copying to library · {formatBytes(download.placementBytes ?? 0)} / {formatBytes(download.placementTotalBytes ?? 0)}</ActivityStats>
      )}
      {category === "active" && transferring && download && <DownloadProgress download={download} vpnDown={vpnDown} />}
      {category === "seeding" && download && !download.stopRequested && <SeedingStats download={download} />}

      {identityAction?.dialog === "match" && (
        <IngestReviewDialog
          item={item}
          catalog={catalog}
          // A parked item is being resolved; anything else reaching this dialog is matched ahead of time.
          mode={item.status === "NeedsReview" ? "resolve" : "prematch"}
          open={reviewOpen}
          onOpenChange={setReviewOpen}
          onMatched={() => {
            setReviewOpen(false);
            invalidate();
          }}
        />
      )}

      {identityAction?.dialog === "pin" && (
        <IngestPinDialog
          item={item}
          catalog={catalog}
          open={pinOpen}
          onOpenChange={setPinOpen}
          onPinned={() => {
            setPinOpen(false);
            invalidate();
          }}
        />
      )}

      <RemoveDialog
        open={confirmOpen}
        onOpenChange={setConfirmOpen}
        title={title}
        published={published}
        onConfirm={() => {
          remove.mutate();
          setConfirmOpen(false);
        }}
      />
    </ActivityCard>
  );
}

// A labelled category inside a tab (moving, converting, downloads): a small icon + label header over a stack
// of that category's cards. The header carries the icon, so the cards themselves don't repeat it.
function ActivityGroup({ icon: Icon, label, children }: { icon: LucideIcon; label: string; children: ReactNode }) {
  return (
    <section className="flex flex-col gap-2">
      <div className="text-muted-foreground flex items-center gap-1.5 text-xs font-medium">
        <Icon className="size-3.5" aria-hidden />
        {label}
      </div>
      <div className="flex flex-col gap-3">{children}</div>
    </section>
  );
}

// A cross-catalog move in flight: file bytes are being relocated (a copy across volumes, an instant rename
// within one). Full progress bar with the live speed/ETA below (per-byte, pushed over SSE), mirroring a
// download card. Labels can be absent for a move stranded by a restart; speed/ETA until the first tick.
function MoveProgressRow({ move }: { move: LibraryMoveJob }) {
  return (
    <ActivityCard>
      <ManagementJobLink id={move.itemId} />
      <ActivityCardHeader
        title={
          <>
            Moving {move.title ? <span title={move.title}>“{move.title}”</span> : "item"}
            {move.targetCatalogName && <span className="text-muted-foreground font-normal"> → {move.targetCatalogName}</span>}
          </>
        }
        // Waiting behind the move that's copying now — the queued line replaces the bar and stats below.
        note={move.queued ? <ActivityQueued /> : undefined}
      />
      {!move.queued && (
        <ActivityProgress value={move.progress}>
          {/* Speed/ETA are each present only mid-copy — the 100% tick has a rate but no ETA — so gate them apart. */}
          <ActivityStats>
            <span>{move.progress}%</span>
            {move.bytesPerSecond != null && <span>{formatSpeed(move.bytesPerSecond)}</span>}
            {move.etaSeconds != null && <span>ETA {formatEta(move.etaSeconds)}</span>}
          </ActivityStats>
        </ActivityProgress>
      )}
    </ActivityCard>
  );
}

function DownloadProgress({ download, vpnDown }: { download: Download; vpnDown: boolean }) {
  const percent = download.percentComplete ?? 0;
  // Prefer the engine's own ETA (derived from real piece completion); fall back to a local estimate for
  // older engine builds that don't report one.
  const eta =
    download.etaSeconds ??
    (download.downloadRateBytesPerSecond && download.sizeBytes
      ? (download.sizeBytes * (1 - percent / 100)) / download.downloadRateBytesPerSecond
      : null);

  const active = !vpnDown && !isDownloadPaused(download);
  // Size readout stays outside the paused/VPN-down branch below: rates and ETA are meaningless once a
  // transfer stops, but how much is already on disk still is.
  const transferred = transferredBytes(download);

  return (
    <ActivityProgress value={percent}>
      <ActivityStats>
        <span>{formatPercent(download.percentComplete)}</span>
        {transferred != null && (
          <span>
            {formatBytes(transferred)} / {formatBytes(download.sizeBytes)}
          </span>
        )}
        {vpnDown ? (
          // Transfer is gated by the killswitch — show why instead of a misleading 0 B/s.
          <span className="text-amber-500">Paused · VPN down</span>
        ) : isDownloadPaused(download) ? (
          // Rates/ETA are meaningless (and stale) while paused — say "Paused" instead of misleading numbers.
          <span>Paused</span>
        ) : (
          <>
            <span>↓ {formatSpeed(download.downloadRateBytesPerSecond)}</span>
            <span>↑ {formatSpeed(download.uploadRateBytesPerSecond)}</span>
            <span>ETA {formatEta(eta)}</span>
          </>
        )}
      </ActivityStats>
      {active && <PeerStats download={download} />}
    </ActivityProgress>
  );
}

// Peer/piece breakdown shown during an active download. Many `availablePeers` (known from
// trackers/DHT/PEX but not connected) while `peers` (connected) stays low is the tell-tale of a
// connectivity/port-forwarding problem behind the VPN rather than a peer-discovery one.
function PeerStats({ download }: { download: Download }) {
  const parts: string[] = [`${download.peers ?? 0} peers`];
  if (download.seeds != null || download.leeches != null) {
    parts.push(`${download.seeds ?? 0} seeds · ${download.leeches ?? 0} leeches`);
  }
  if (download.availablePeers != null && download.availablePeers > 0) {
    parts.push(`${download.availablePeers} known`);
  }
  if (download.totalPieces != null && download.totalPieces > 0) {
    parts.push(`${download.completePieces ?? 0}/${download.totalPieces} pieces`);
  }

  return (
    <ActivityStats tone="muted">
      {parts.map((part, index) => (
        <span key={index}>{part}</span>
      ))}
    </ActivityStats>
  );
}

function SeedingStats({ download }: { download: Download }) {
  return (
    <ActivityStats>
      <span>↑ {formatSpeed(download.uploadRateBytesPerSecond)}</span>
      <span>ratio {download.ratio?.toFixed(2) ?? "—"}</span>
      <span>{formatBytes(download.sizeBytes)} retained</span>
      <span>{download.peers ?? 0} peers</span>
    </ActivityStats>
  );
}

// The torrent's files are detail-on-demand: a compact count on the card, the full list (capped) in a
// tooltip, so a multi-file pack doesn't push three lines of paths onto every card.
function FilesTooltip({ files }: { files: IngestSourceFile[] }) {
  const max = 12;
  const shown = files.slice(0, max);
  const rest = files.length - shown.length;
  return (
    <Tooltip>
      <TooltipTrigger
        render={
          <button
            type="button"
            className="text-muted-foreground focus-visible:ring-ring w-fit rounded-sm text-xs underline decoration-dotted underline-offset-2 outline-none focus-visible:ring-2"
          >
            {files.length} file{files.length > 1 ? "s" : ""}
          </button>
        }
      />
      <TooltipContent className="max-w-md">
        <ul className="flex flex-col gap-0.5 font-mono text-xs">
          {shown.map((file) => (
            <li key={file.id} className="break-all">
              {displayIngestPath(file.relativePath)}
            </li>
          ))}
          {rest > 0 && (
            <li className="opacity-70">
              +{rest} more file{rest > 1 ? "s" : ""}
            </li>
          )}
        </ul>
      </TooltipContent>
    </Tooltip>
  );
}

function RemoveDialog({
  open,
  onOpenChange,
  title,
  published,
  onConfirm,
}: {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  title: string;
  published: boolean;
  onConfirm: () => void;
}) {
  return (
    <AlertDialog open={open} onOpenChange={onOpenChange}>
      <AlertDialogContent className="sm:max-w-md">
        <AlertDialogHeader>
          <AlertDialogTitle>Remove item?</AlertDialogTitle>
          <AlertDialogDescription>
            Remove <span className="text-foreground font-medium">{title}</span> from Activity.{" "}
            {published
              ? "The published item stays in your library — delete it from its detail page."
              : "Any in-progress download and staging files are cleaned up."}
          </AlertDialogDescription>
        </AlertDialogHeader>

        <AlertDialogFooter>
          <AlertDialogCancel size="sm">Cancel</AlertDialogCancel>
          <AlertDialogAction variant="destructive" size="sm" onClick={onConfirm}>
            Remove
          </AlertDialogAction>
        </AlertDialogFooter>
      </AlertDialogContent>
    </AlertDialog>
  );
}

function ClearDoneDialog({
  open,
  onOpenChange,
  count,
  onConfirm,
}: {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  count: number;
  onConfirm: () => void;
}) {
  return (
    <AlertDialog open={open} onOpenChange={onOpenChange}>
      <AlertDialogContent className="sm:max-w-md">
        <AlertDialogHeader>
          <AlertDialogTitle>Delete all completed items?</AlertDialogTitle>
          <AlertDialogDescription>
            Remove{" "}
            <span className="text-foreground font-medium">
              {count} completed item{count === 1 ? "" : "s"}
            </span>{" "}
            from Activity, including finished conversions. Published items and converted versions stay in your
            library — this only clears the Done list.
          </AlertDialogDescription>
        </AlertDialogHeader>

        <AlertDialogFooter>
          <AlertDialogCancel size="sm">Cancel</AlertDialogCancel>
          <AlertDialogAction variant="destructive" size="sm" onClick={onConfirm}>
            Delete all
          </AlertDialogAction>
        </AlertDialogFooter>
      </AlertDialogContent>
    </AlertDialog>
  );
}
