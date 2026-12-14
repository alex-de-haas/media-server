---
created: 2026-12-07
updated: 2026-12-14
summary: Administrators search Jackett trackers or an existing Torznab feed from Activity or a movie and send a selected release to a writable catalog.
components: [src/api, src/web]
---

# Torznab Release Search

## Connect a source

To choose Jackett trackers by name, open
[Settings → Indexers](../indexer-settings/feature.md). A search combines releases
from the enabled trackers, showing the originating tracker for each release. If a
tracker fails, available results remain selectable and the dialog identifies the
trackers it could not search.

Media Server also supports a single feed through the **Torznab indexer URL**
(`TORZNAB_URL`) in its Hosty settings.
With Jackett, configure the trackers in Jackett and use the Torznab feed address of the
desired indexer or group, for example
`https://jackett.example/api/v2.0/indexers/my-indexer/results/torznab/`.
Use an address reachable from the Media Server API service. Put the key in the separate
secret **Torznab API key** (`TORZNAB_API_KEY`) setting. An anonymous source can leave it empty.
The address takes no user information or query string. Jackett and other compatible
providers use the same settings. This feed is active until an administrator saves a
Jackett connection in Media Server.

For all trackers configured in one Jackett server, use
`https://jackett.example/api/v2.0/indexers/all/results/torznab/`.
To include only a group, assign those trackers a tag such as `media` in Jackett and
use `tag:media` in place of `all`. Changing the group's membership in Jackett
applies to the next search with the same Media Server URL.
See the [Jackett API documentation](https://github.com/Jackett/Jackett#filter-indexers).

## Find and add a release

On **Activity**, use **Find torrents** next to **Add torrent** to enter a search query.
The server runs a text search across the enabled trackers without a category filter.
Select a result and an online, writable movie, series, or anime catalog to add it to downloads.

Administrators can use **Find releases** on a movie detail page or in a movie preview
opened from discovery, the calendar or search. The server reads the indexer's capabilities,
uses a supported movie identifier (TMDb or IMDb), and falls back to a supported text search with
the title and available year. If the indexer advertises the Movies category, the server
tries these searches in that category first. If they return no releases, it repeats them
without a category filter. Indexers that omit the Movies category are searched without
the filter from the start.

Each result shows the release name, source and any available
resolution, size and seeder count. The resolution is inferred from the release name.
When the indexer supplies a tracker page URL, the release name opens it in a new tab.
Choose the release using the selection control or the rest of the row.

Select a release and a writable movie catalog to hand the torrent to the ordinary
[torrent intake](../torrents-and-organizer/feature.md), including the catalog's seeding
policy. Searches and selections are manual. Calendar tracking and reminders keep their
existing behavior. The remaining automation is tracked in
[Watchlist and Discovery](../watchlist-and-discovery/plan.md).

The browser receives an opaque, temporary selection ID. The API resolves magnet links
and torrent downloads served by the configured source. Downloads can redirect to a
magnet or another URL on that origin. Searching again refreshes expired results.

## Testing Expectations

- Exercise capability negotiation, search fallback, Jackett RSS fields and optional metadata with fixture responses.
- Verify that an empty Movies category triggers an unfiltered search and a match in the category stops the search.
- Test result expiry, restricted download links, invalid catalogs, and handing a validated selection to torrent intake.
- Verify that a tracker page opens in a new tab without changing the selected release and that releases without a page remain selectable.
- Exercise the movie detail and preview actions, unavailable sources, an empty result set and manual selection.
- Verify that Activity searches the entered text without a movie category, accepts a series or anime destination, and restricts search to administrators.
