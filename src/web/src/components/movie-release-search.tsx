"use client";

import { useId, useState } from "react";
import Link from "next/link";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Search } from "lucide-react";
import { useSession } from "@/components/app-shell";
import { Button } from "@/components/ui/button";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle, DialogTrigger } from "@/components/ui/dialog";
import { Field, FieldLabel } from "@/components/ui/field";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { formatBytes } from "@/lib/format";
import { mediaServer, type ReleaseSearchMovie } from "@/lib/media-server";
import { toast } from "@/lib/toast";
import { errorMessage } from "@/lib/ui";

export function MovieReleaseSearch({ movie, catalogId }: { movie: ReleaseSearchMovie; catalogId?: string | null }) {
  const { role } = useSession();
  if (role !== "admin") return null;
  return <ReleaseDialog movie={movie} ownedCatalogId={catalogId} />;
}

function ReleaseDialog({ movie, ownedCatalogId }: { movie: ReleaseSearchMovie; ownedCatalogId?: string | null }) {
  const [open, setOpen] = useState(false);
  const [catalogId, setCatalogId] = useState<string | null>(null);
  const [releaseId, setReleaseId] = useState<string | null>(null);
  const catalogField = useId();
  const releaseGroup = useId();
  const client = useQueryClient();
  const { title, year, tmdbId, imdbId } = movie;
  const search = useQuery({
    queryKey: ["movie-releases", title, year, tmdbId, imdbId],
    queryFn: ({ signal }) => mediaServer.searchMovieReleases({ title, year, tmdbId, imdbId }, signal),
    enabled: open,
    staleTime: 0,
    retry: false,
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
  });
  const releases = search.data?.releases ?? [];
  const catalogs = useQuery({
    queryKey: ["catalogs"],
    queryFn: mediaServer.listCatalogs,
    enabled: open && releases.length > 0,
  });
  const destinations = (catalogs.data ?? []).filter(catalog =>
    catalog.type === "Movie" && !catalog.readOnly && catalog.online && !catalog.unanchored &&
    (!ownedCatalogId || ownedCatalogId === catalog.id),
  );
  const destination = destinations.find(catalog => catalog.id === catalogId) ??
    (destinations.length === 1 ? destinations[0] : undefined);
  const selected = releases.find(release => release.id === releaseId);
  const grab = useMutation({
    mutationFn: ({ id, catalog }: { id: string; catalog: string }) => mediaServer.grabMovieRelease(id, catalog),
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

  return (
    <Dialog open={open} onOpenChange={next => {
      if (grab.isPending) return;
      if (next) {
        setReleaseId(null);
        setCatalogId(null);
        grab.reset();
      }
      setOpen(next);
    }}>
      <DialogTrigger render={<Button variant="outline" size="sm" />}>
        <Search aria-hidden /> Find releases
      </DialogTrigger>
      <DialogContent className="max-h-[85dvh] sm:max-w-2xl">
        <DialogHeader>
          <DialogTitle>Find releases</DialogTitle>
          <DialogDescription>{title}{year != null && ` (${year})`}</DialogDescription>
        </DialogHeader>
        {!search.isFetching && !search.isError && !!search.data?.failedTrackers?.length && (
          <p role="status" className="text-sm">Couldn’t search {search.data.failedTrackers.join(", ")}.</p>
        )}
        {search.isFetching ? (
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
            <Button variant="outline" size="sm" onClick={refresh}>Search again</Button>
          </div>
        ) : (
          <>
            <fieldset className="min-h-0 overflow-y-auto rounded-md border" disabled={grab.isPending}>
              <legend className="sr-only">Releases for {title}</legend>
              {releases.map(release => (
                <label key={release.id} className="flex cursor-pointer items-start gap-3 border-b p-3 text-sm last:border-b-0 has-checked:bg-accent">
                  <input type="radio" name={releaseGroup} className="mt-1 shrink-0 accent-primary"
                    checked={release.id === releaseId} onChange={() => { setReleaseId(release.id); grab.reset(); }} />
                  <span className="min-w-0">
                    <span className="block wrap-anywhere font-medium">{release.title}</span>
                    <span className="text-muted-foreground text-xs">{[
                      release.source, release.quality, release.sizeBytes == null ? null : formatBytes(release.sizeBytes),
                      release.seeders == null ? null : `${release.seeders} ${release.seeders === 1 ? "seeder" : "seeders"}`,
                    ].filter(Boolean).join(" · ")}</span>
                  </span>
                </label>
              ))}
            </fieldset>
            {catalogs.isPending ? (
              <p role="status" className="text-sm">Loading catalogs…</p>
            ) : catalogs.isError ? (
              <div role="alert" className="text-sm">{errorMessage(catalogs.error)} <Button variant="link" onClick={() => void catalogs.refetch()}>Retry catalogs</Button></div>
            ) : destinations.length === 0 ? (
              <p className="text-muted-foreground text-sm">
                {ownedCatalogId ? "This movie’s catalog is unavailable for downloads." : "An online, writable movie catalog is required for downloads."}
              </p>
            ) : (
              <Field>
                <FieldLabel htmlFor={catalogField}>Destination catalog</FieldLabel>
                <Select value={destination?.id ?? null} onValueChange={setCatalogId}
                  items={destinations.map(catalog => ({ value: catalog.id, label: catalog.name }))}
                  disabled={grab.isPending || destinations.length === 1}>
                  <SelectTrigger id={catalogField} className="w-full"><SelectValue placeholder="Choose a movie catalog…" /></SelectTrigger>
                  <SelectContent>
                    {destinations.map(catalog => <SelectItem key={catalog.id} value={catalog.id}>{catalog.name}</SelectItem>)}
                  </SelectContent>
                </Select>
              </Field>
            )}
            {grab.isError && <p role="alert" className="text-destructive text-sm">{errorMessage(grab.error)}</p>}
            <DialogFooter>
              <Button variant="ghost" disabled={grab.isPending} onClick={refresh}>Search again</Button>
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
