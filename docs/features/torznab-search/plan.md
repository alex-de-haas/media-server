---
status: Blocked
created: 2026-12-07
updated: 2026-12-07
summary: Search a configured Torznab provider from a movie and send a manually selected release to an existing catalog.
components: [src/api, src/web]
---

# Interactive Torznab Release Search

The operator approved interactive movie search using Jackett as a compatible provider.
Configure an optional Torznab indexer URL and API key through Hosty app settings.
Jackett can expose a configured tracker or group through that endpoint.
Reuse the torrent intake and writable movie catalogs for the selected release.

## Deliverables

- [x] D1. Read source capabilities, query by supported movie identity or title, and return releases with source, quality hints, size and seeders when available.
- [x] D2. Let an operator search from a movie and send a selected result to a writable movie catalog, keeping provider links and keys on the server.
- [x] D3. Verify parsing, source failures, lookup and intake, and document connection setup.
- [ ] D4. Verify the movie search dialog and manual selection in the Core-managed browser preview.

## Verification

The provider, endpoint and web-client tests cover fixture responses and manual handoff.
Three Playwright cases exercise the operator's preview and detail actions and viewer access.
Browser verification is blocked on installation review in the isolated child Core.
