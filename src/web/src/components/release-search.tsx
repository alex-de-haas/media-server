"use client";

import { useId, useState } from "react";
import Link from "next/link";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Search } from "lucide-react";
import { useSession } from "@/components/app-shell";
import { Button } from "@/components/ui/button";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle, DialogTrigger } from "@/components/ui/dialog";
import { Field, FieldLabel } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { formatBytes } from "@/lib/format";
import { mediaServer, type Catalog, type ReleaseSearchMovie } from "@/lib/media-server";
import { toast } from "@/lib/toast";
import { errorMessage } from "@/lib/ui";

export function MovieReleaseSearch({ movie, catalogId }: { movie: ReleaseSearchMovie; catalogId?: string | null }) {
  const { role } = useSession();
  if (role !== "admin") return null;
  return <ReleaseDialog movie={movie} ownedCatalogId={catalogId} />;
}

export function TorrentSearch() {
  const { role } = useSession();
  if (role !== "admin") return null;
  return <ReleaseDialog />;
}

function ReleaseDialog({ movie, ownedCatalogId }: { movie?: ReleaseSearchMovie; ownedCatalogId?: string | null }) {
  const [open, setOpen] = useState(false);
  const [draft, setDraft] = useState("");
  const [query, setQuery] = useState("");
  const [catalogId, setCatalogId] = useState<string | null>(null);
  const [releaseId, setReleaseId] = useState<string | null>(null);
  const catalogField = useId();
  const queryField = useId();
  const releaseGroup = useId();
  const client = useQueryClient();
  const label = movie ? "Find releases" : "Find torrents";
  const catalogTypeLabel = movie ? "movie catalog" : "catalog";
  const text = draft.trim();
  const showSearch = !!movie || (!!query && text === query);
  const search = useQuery({
    queryKey: movie ? ["movie-releases", movie.title, movie.year, movie.tmdbId, movie.imdbId] : ["torrent-search", query],
    queryFn: ({ signal }) => movie ? mediaServer.searchMovieReleases(movie, signal) : mediaServer.searchTorrents(query, signal),
    enabled: open && (!!movie || !!query),
    staleTime: 0,
    retry: false,
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
  });
  const releases = search.data?.releases ?? [];
  const catalogs = useQuery({
    queryKey: ["catalogs"],
    queryFn: mediaServer.listCatalogs,
    enabled: open && showSearch && releases.length > 0,
  });
  const destinations = (catalogs.data ?? []).filter(catalog =>
    (!movie || catalog.type === "Movie") && !catalog.readOnly && catalog.online && !catalog.unanchored &&
    (!ownedCatalogId || ownedCatalogId === catalog.id),
  );
  const catalogLabel = (catalog: Catalog) => movie ? catalog.name : `${catalog.name} (${catalog.type})`;
  const destination = destinations.find(catalog => catalog.id === catalogId) ??
    (destinations.length === 1 ? destinations[0] : undefined);
  const selected = releases.find(release => release.id === releaseId);
  const grab = useMutation({
    mutationFn: ({ id, catalog }: { id: string; catalog: string }) => mediaServer.grabRelease(id, catalog),
    onSuccess: () => {
      void client.invalidateQueries({ queryKey: ["downloads"] });
      void client.invalidateQueries({ queryKey: ["ingest"] });
      toast.success("Release added to downloads");
      setOpen(false);
    },
  });

  function refresh() {
    setReleaseId(null);
    grab.reset();
    void search.refetch();
  }

  function submitSearch() {
    if (!text || grab.isPending) return;
    if (text === query) {
      if (!search.isFetching) refresh();
      return;
    }
    setReleaseId(null);
    grab.reset();
    setQuery(text);
  }

  return (
    <Dialog open={open} onOpenChange={next => {
      if (grab.isPending) return;
      setQuery("");
      if (next) {
        setDraft("");
        setReleaseId(null);
        setCatalogId(null);
        grab.reset();
      }
      setOpen(next);
    }}>
      <DialogTrigger render={<Button variant="outline" size="sm" />}>
        <Search aria-hidden /> {label}
      </DialogTrigger>
      <DialogContent className="max-h-[85dvh] sm:max-w-2xl">
        <DialogHeader>
          <DialogTitle>{label}</DialogTitle>
          {movie ? (
            <DialogDescription>{movie.title}{movie.year != null && ` (${movie.year})`}</DialogDescription>
          ) : (
            <DialogDescription className="sr-only">Search enabled indexers for a torrent to download.</DialogDescription>
          )}
        </DialogHeader>
        {!movie && (
          <form onSubmit={event => { event.preventDefault(); submitSearch(); }}>
            <Field>
              <FieldLabel htmlFor={queryField}>Search query</FieldLabel>
              <div className="flex items-center gap-2">
                <Input id={queryField} type="search" maxLength={512} value={draft}
                  onChange={event => setDraft(event.target.value)} disabled={grab.isPending} />
                <Button type="submit" disabled={!text || grab.isPending || (text === query && search.isFetching)}>Search</Button>
              </div>
            </Field>
          </form>
        )}
        {showSearch && !search.isFetching && !search.isError && !!search.data?.failedTrackers?.length && (
          <p role="status" className="text-sm">Couldn’t search {search.data.failedTrackers.join(", ")}.</p>
        )}
        {!showSearch ? null : search.isFetching ? (
          <p role="status" className="text-muted-foreground text-sm">Searching for releases…</p>
        ) : search.isError ? (
          <div role="alert" className="space-y-2 text-sm">
            <p>{errorMessage(search.error)}</p>
            <Button variant="outline" size="sm" onClick={refresh}>Retry search</Button>
          </div>
        ) : !search.data?.configured ? (
          <p className="text-muted-foreground text-sm">
            To search for releases, connect Jackett and enable trackers in{" "}
            <Link href="/settings?tab=indexers" className="underline underline-offset-4">Indexer settings</Link>.
          </p>
        ) : !releases.length ? (
          <div className="space-y-2">
            <p role="status" className="text-muted-foreground text-sm">No releases found.</p>
            {movie && <Button variant="outline" size="sm" onClick={refresh}>Search again</Button>}
          </div>
        ) : (
          <>
            <fieldset className="min-h-0 overflow-y-auto rounded-md border" disabled={grab.isPending}>
              <legend className="sr-only">Releases for {movie?.title ?? query}</legend>
              {releases.map(release => {
                const radioId = `${releaseGroup}-${release.id}`;
                const titleId = `${radioId}-title`;
                const summary = [
                  release.source, release.quality, release.sizeBytes == null ? null : formatBytes(release.sizeBytes),
                  release.seeders == null ? null : `${release.seeders} ${release.seeders === 1 ? "seeder" : "seeders"}`,
                ].filter(Boolean).join(" · ");
                return (
                  <div key={release.id} className="relative flex items-start gap-3 border-b p-3 text-sm last:border-b-0 has-checked:bg-accent">
                    <input id={radioId} type="radio" name={releaseGroup} aria-labelledby={titleId}
                      className="relative z-10 mt-1 shrink-0 cursor-pointer accent-primary"
                      checked={release.id === releaseId} onChange={() => { setReleaseId(release.id); grab.reset(); }} />
                    <div className="min-w-0">
                      {release.detailsUrl ? (
                        <a id={titleId} href={release.detailsUrl} target="_blank" rel="noopener noreferrer"
                          className="relative z-10 inline-block wrap-anywhere font-medium underline underline-offset-4">
                          {release.title}
                        </a>
                      ) : (
                        <label id={titleId} htmlFor={radioId}
                          className="relative z-10 block cursor-pointer wrap-anywhere font-medium">
                          {release.title}
                        </label>
                      )}
                      {/* Extend the radio label across the row beneath the title and input. */}
                      <label htmlFor={radioId}
                        className="block text-muted-foreground text-xs after:absolute after:inset-0 after:cursor-pointer">
                        {summary}
                      </label>
                    </div>
                  </div>
                );
              })}
            </fieldset>
            {catalogs.isPending ? (
              <p role="status" className="text-sm">Loading catalogs…</p>
            ) : catalogs.isError ? (
              <div role="alert" className="text-sm">{errorMessage(catalogs.error)} <Button variant="link" onClick={() => void catalogs.refetch()}>Retry catalogs</Button></div>
            ) : destinations.length === 0 ? (
              <p className="text-muted-foreground text-sm">
                {ownedCatalogId
                  ? "This movie’s catalog is unavailable for downloads."
                  : `An online, writable ${catalogTypeLabel} is required for downloads.`}
              </p>
            ) : (
              <Field>
                <FieldLabel htmlFor={catalogField}>Destination catalog</FieldLabel>
                <Select value={destination?.id ?? null} onValueChange={setCatalogId}
                  items={destinations.map(catalog => ({ value: catalog.id, label: catalogLabel(catalog) }))}
                  disabled={grab.isPending || destinations.length === 1}>
                  <SelectTrigger id={catalogField} className="w-full"><SelectValue placeholder={`Choose a ${catalogTypeLabel}…`} /></SelectTrigger>
                  <SelectContent>
                    {destinations.map(catalog => <SelectItem key={catalog.id} value={catalog.id}>{catalogLabel(catalog)}</SelectItem>)}
                  </SelectContent>
                </Select>
              </Field>
            )}
            {grab.isError && <p role="alert" className="text-destructive text-sm">{errorMessage(grab.error)}</p>}
            <DialogFooter>
              {movie && <Button variant="ghost" disabled={grab.isPending} onClick={refresh}>Search again</Button>}
              <Button disabled={!selected || !destination || grab.isPending} onClick={() => {
                if (selected && destination && !grab.isPending) grab.mutate({ id: selected.id, catalog: destination.id });
              }}>{grab.isPending ? "Adding…" : "Add to downloads"}</Button>
            </DialogFooter>
          </>
        )}
      </DialogContent>
    </Dialog>
  );
}
