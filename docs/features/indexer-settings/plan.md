---
status: Blocked
created: 2026-12-09
updated: 2026-12-09
summary: Let administrators connect Jackett once and choose which of its configured indexers Media Server searches.
components: [src/api, src/web]
---

# Indexer Settings

The [settings page](feature.md) and [movie release search](../torznab-search/feature.md)
support the approved single-server Jackett workflow. Browser verification remains open.

## Deliverables

- [x] D1. Add an admin-only Indexers tab to Settings for one Jackett server. Accept its base address and API key, test the connection, and let an administrator replace the saved key. Keep the key in the server-side secret store and never return it in a settings response.
- [x] D2. Load the names and IDs of configured trackers from Jackett. Allow the administrator to refresh the list and save either all trackers or a named selection. All includes trackers configured later. An empty selection disables search. Persist changes across restarts and apply them to the next search.
- [x] D3. Search the selected trackers and show their names in the existing result list. Keep results from healthy trackers when another fails, report partial failures, and resolve each selected release through its original source. Continue to honor the existing Torznab endpoint and key until the administrator switches to the new settings.
- [ ] D4. Verify discovery, settings persistence, admin access, compatibility with existing configurations, and the search-to-download flow with two fixture trackers. Exercise the settings and release search together in an isolated browser preview.

## Design choice

The operator approved one Jackett connection with tracker selection on 2026-12-09.
Adding a tracker account and signing in to it takes place in Jackett.

## Verification

Backend fixtures exercise two trackers, selection changes, a newly configured tracker,
a partial failure, and the handoff to torrent intake. The migration test upgrades an
existing database and reads the saved settings through a fresh context.

The Core-managed child is running and its Media Server installation is pending operator
review. After installation, verify the admin settings and the release dialog through the
child's normal login using test data.
