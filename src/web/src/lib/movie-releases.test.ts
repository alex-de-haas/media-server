import { beforeEach, expect, it, vi } from "vitest";
import { apiFetch, apiJson } from "@/lib/api";
import { mediaServer } from "./media-server";

vi.mock("@/lib/api", () => ({ apiFetch: vi.fn(), apiJson: vi.fn() }));
beforeEach(() => vi.clearAllMocks());

it("tests the Jackett connection with its key in the body and saves tracker changes without resending the key", async () => {
  const baseUrl = "https://jackett.example/proxy";
  const connection = { baseUrl, apiKey: "fixture-key" };
  const selection = { baseUrl, all: false, selectedIds: ["archive"] };
  await mediaServer.discoverIndexers(connection);
  await mediaServer.updateIndexerSettings(selection);
  expect(apiJson).toHaveBeenNthCalledWith(1, "/api/proxy/api/settings/indexers/discover", {
    method: "POST",
    headers: { "content-type": "application/json" },
    body: JSON.stringify(connection),
    signal: undefined,
  });
  expect(apiJson).toHaveBeenNthCalledWith(2, "/api/proxy/api/settings/indexers", {
    method: "PUT",
    headers: { "content-type": "application/json" },
    body: JSON.stringify(selection),
  });
});

it("searches the BFF by title and available movie identifiers", async () => {
  const signal = new AbortController().signal;
  await mediaServer.searchMovieReleases({ title: "Léon & Mathilda", tmdbId: "101", imdbId: "tt0110413", year: 1994 }, signal);
  const [path, init] = vi.mocked(apiJson).mock.calls[0];
  const url = new URL(path, "https://media.test");
  expect(url.pathname).toBe("/api/proxy/api/discovery/releases");
  expect(Object.fromEntries(url.searchParams)).toEqual({ title: "Léon & Mathilda", year: "1994", tmdbId: "101", imdbId: "tt0110413" });
  expect(init?.signal).toBe(signal);
});

it("allows movie title search with no provider ID or year", async () => {
  await mediaServer.searchMovieReleases({ title: "Arrival" });
  expect(vi.mocked(apiJson).mock.calls[0][0]).toBe("/api/proxy/api/discovery/releases?title=Arrival");
});

it("searches indexers using the free-text query", async () => {
  const signal = new AbortController().signal;
  await mediaServer.searchTorrents("Сериал S01 & bonus", signal);
  const [path, init] = vi.mocked(apiJson).mock.calls[0];
  const url = new URL(path, "https://media.test");
  expect(url.pathname).toBe("/api/proxy/api/discovery/releases/search");
  expect(Object.fromEntries(url.searchParams)).toEqual({ q: "Сериал S01 & bonus" });
  expect(init?.signal).toBe(signal);
});

it("submits only the opaque release ID and chosen destination to intake", async () => {
  await mediaServer.grabRelease("result-id", "movie-catalog");
  expect(apiFetch).toHaveBeenCalledWith("/api/proxy/api/discovery/releases/result-id/grab", {
    method: "POST",
    headers: { "content-type": "application/json" },
    body: JSON.stringify({ catalogId: "movie-catalog" }),
  });
});
