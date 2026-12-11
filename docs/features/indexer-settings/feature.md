---
created: 2026-12-09
updated: 2026-12-10
summary: Administrators connect one Jackett server and choose all its configured trackers or a named selection for movie release searches.
components: [src/api, src/web]
---

# Indexer Settings

Open **Settings → Indexers** as a Media Server administrator. Enter the Jackett server
URL (for example `http://jackett:9117`) and its API key, then select **Test connection**.
The URL must be reachable from the Media Server API and can include a reverse-proxy
path. Jackett supplies the names of the trackers already configured there.

Select **All configured trackers, including new ones** or **Choose trackers**, then
**Save**. The next [movie release search](../torznab-search/feature.md) uses that
selection. An empty named selection turns release search off. Configure tracker
accounts in Jackett and use **Refresh trackers** here to update the list.

Hosty Core stores the key. When you revisit the tab, leave the key field blank to
keep the saved key for the same server. Enter a key when changing servers. The
previous Hosty Torznab settings apply until you save the first Jackett connection.

## Testing Expectations

On 2026-12-10 the operator accepted the feature after several days of use and
waived the remaining browser check in the isolated preview. All 44 Jackett and
Torznab backend tests passed at `e7807ce`.

- Discover two configured trackers and save a selection by ID. Reopen settings and search.
- Add a tracker in Jackett and verify that the all-trackers mode includes it.
- Test an empty selection, a failed connection test, a partially unavailable set of
  trackers, and the download of a release through its original source.
- Verify admin access on every settings endpoint and check that the browser never
  receives the stored key.
- Interrupt a key change and verify that cleanup removes abandoned Jackett keys
  while preserving the saved connection and a replacement in progress.
