"use client";

import { useState } from "react";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Field, FieldLabel } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { mediaServer, type IndexerSettings, type JackettIndexer } from "@/lib/media-server";
import { toast } from "@/lib/toast";
import { errorMessage } from "@/lib/ui";

const settingsKey = ["indexer-settings"];
const trackersKey = (url: string | null) => ["jackett-trackers", url];
const trimUrl = (value: string) => value.trim().replace(/\/+$/, "");

export function IndexerSettingsSection() {
  const settings = useQuery({ queryKey: settingsKey, queryFn: mediaServer.getIndexerSettings });
  if (settings.isPending) return <p role="status">Loading indexer settings…</p>;
  if (settings.isError) return (
    <div role="alert">
      {errorMessage(settings.error)} <Button variant="link" onClick={() => void settings.refetch()}>Retry</Button>
    </div>
  );
  return <IndexerForm saved={settings.data} />;
}

function IndexerForm({ saved }: { saved: IndexerSettings }) {
  const client = useQueryClient();
  const [baseUrl, setBaseUrl] = useState(saved.baseUrl ?? "");
  const [apiKey, setApiKey] = useState("");
  const [all, setAll] = useState(saved.all);
  const [selectedIds, setSelectedIds] = useState(saved.selectedIds);
  const [tested, setTested] = useState<JackettIndexer[] | null>(null);
  const [busy, setBusy] = useState<"test" | "save" | null>(null);
  const [failure, setFailure] = useState<string | null>(null);

  const sameUrl = !!saved.baseUrl && trimUrl(baseUrl) === trimUrl(saved.baseUrl);
  const savedConnection = sameUrl && saved.hasApiKey && !apiKey;
  const connection = { baseUrl: baseUrl.trim(), ...(apiKey.trim() && { apiKey: apiKey.trim() }) };
  const canConnect = !!connection.baseUrl && (savedConnection || !!connection.apiKey);
  const known = useQuery({
    queryKey: trackersKey(saved.baseUrl),
    queryFn: ({ signal }) => mediaServer.discoverIndexers({ baseUrl: saved.baseUrl! }, signal),
    enabled: savedConnection,
    staleTime: 60_000,
    refetchOnWindowFocus: false,
    retry: false,
  });
  const trackers = tested ?? (savedConnection ? known.data?.indexers : undefined);
  const missingIds = selectedIds.filter(id => !trackers?.some(tracker => tracker.id === id));
  const dirty = !sameUrl || !!apiKey || all !== saved.all ||
    (!all && (saved.selectedIds.length !== selectedIds.length || selectedIds.some(id => !saved.selectedIds.includes(id))));
  const error = failure ?? (savedConnection && known.error ? errorMessage(known.error) : null);

  async function testConnection() {
    setBusy("test");
    setFailure(null);
    try {
      const result = await mediaServer.discoverIndexers(connection);
      if (savedConnection) client.setQueryData(trackersKey(saved.baseUrl), result);
      else setTested(result.indexers);
    } catch (error) {
      setTested(null);
      setFailure(errorMessage(error));
    } finally {
      setBusy(null);
    }
  }

  async function save() {
    setBusy("save");
    setFailure(null);
    try {
      const next = await mediaServer.updateIndexerSettings({ ...connection, all, selectedIds: all ? [] : selectedIds });
      if (trackers) client.setQueryData(trackersKey(next.baseUrl), { indexers: trackers });
      client.setQueryData(settingsKey, next);
      void client.invalidateQueries({ queryKey: ["movie-releases"] });
      setApiKey("");
      setBaseUrl(next.baseUrl ?? "");
      setAll(next.all);
      setSelectedIds(next.selectedIds);
      setTested(null);
      toast.success("Indexer settings saved");
    } catch (error) {
      setFailure(errorMessage(error));
    } finally {
      setBusy(null);
    }
  }

  return (
    <Card>
      <CardHeader>
        <CardTitle>Jackett</CardTitle>
        <CardDescription>Choose which trackers to search for movie releases.</CardDescription>
      </CardHeader>
      <CardContent>
        <form className="max-w-2xl" onSubmit={event => {
          event.preventDefault();
          if (canConnect && dirty && !busy && (savedConnection || tested)) void save();
        }}>
          <fieldset disabled={busy !== null} className="flex min-w-0 flex-col gap-5">
            {saved.legacyConfigured && !saved.baseUrl && (
              <p className="text-muted-foreground text-sm">Movie searches use the Torznab feed in Hosty until you save a Jackett connection here.</p>
            )}
            <Field>
              <FieldLabel htmlFor="jackett-url">Jackett server URL</FieldLabel>
              <Input id="jackett-url" type="url" required placeholder="http://jackett:9117" value={baseUrl} onChange={event => {
                const next = event.target.value;
                if (trimUrl(next) !== trimUrl(baseUrl)) {
                  setTested(null);
                  setSelectedIds([]);
                  setApiKey("");
                }
                setBaseUrl(next);
                setFailure(null);
              }} />
            </Field>
            <Field>
              <FieldLabel htmlFor="jackett-key">API key</FieldLabel>
              <Input id="jackett-key" type="password" autoComplete="new-password" value={apiKey} required={!sameUrl || !saved.hasApiKey}
                placeholder={sameUrl && saved.hasApiKey ? "Leave blank to keep the saved key" : undefined}
                onChange={event => { setApiKey(event.target.value); setTested(null); setFailure(null); }} />
            </Field>
            <div className="flex flex-wrap items-center gap-3">
              <Button type="button" variant="outline" disabled={!canConnect || (savedConnection && known.isFetching)} onClick={() => void testConnection()}>
                {busy === "test" || (savedConnection && known.isFetching) ? "Loading trackers…" :
                  savedConnection || tested ? "Refresh trackers" : "Test connection"}
              </Button>
              {trackers && <span role="status" className="text-muted-foreground text-sm">
                {trackers.length === 0 ? "No trackers configured in Jackett." : `${trackers.length} configured tracker${trackers.length === 1 ? "" : "s"}`}
              </span>}
            </div>
            {error && <p role="alert" className="text-destructive text-sm">{error}</p>}
            {(savedConnection || tested) && (
              <fieldset className="space-y-3">
                <legend className="mb-2 text-sm font-medium">Search trackers</legend>
                <label className="flex items-center gap-2 text-sm">
                  <input type="radio" name="tracker-mode" className="accent-primary" checked={all} onChange={() => setAll(true)} />
                  All configured trackers, including new ones
                </label>
                <label className="flex items-center gap-2 text-sm">
                  <input type="radio" name="tracker-mode" className="accent-primary" checked={!all} onChange={() => setAll(false)} />
                  Choose trackers
                </label>
                {!all && (
                  <div className="space-y-2 pl-5 text-sm">
                    {trackers?.map(tracker => (
                      <label key={tracker.id} className="flex items-center gap-2">
                        <input type="checkbox" className="accent-primary" checked={selectedIds.includes(tracker.id)}
                          onChange={event => setSelectedIds(event.target.checked ? [...selectedIds, tracker.id] : selectedIds.filter(id => id !== tracker.id))} />
                        {tracker.name}
                      </label>
                    ))}
                    {missingIds.map(id => (
                      <label key={id} className="flex items-center gap-2">
                        <input type="checkbox" checked className="accent-primary" onChange={() => setSelectedIds(selectedIds.filter(item => item !== id))} />
                        {id}{trackers && " (unavailable)"}
                      </label>
                    ))}
                    {!selectedIds.length && <p className="text-muted-foreground">With no trackers selected, release search is disabled.</p>}
                  </div>
                )}
              </fieldset>
            )}
            <div>
              <Button type="submit" disabled={!dirty || !canConnect || (!savedConnection && !tested)}>
                {busy === "save" ? "Saving…" : "Save"}
              </Button>
            </div>
          </fieldset>
        </form>
      </CardContent>
    </Card>
  );
}
