import { expect, test } from "@playwright/test";
import { aTitlePreview, movieDetail, setupApp } from "./support";

const release = { id: "release-1", title: "Arrival.2016.1080p", source: "Film Tracker", quality: "1080p", sizeBytes: 1048576, seeders: 0 };
const catalogs = [
  { id: "series", name: "TV", type: "Series", online: true },
  { id: "archive", name: "Archive", type: "Movie", online: true, readOnly: true },
  { id: "movies", name: "Movies", type: "Movie", online: true },
];

test("an operator can choose a release from the preview and add it to a writable movie catalog", async ({ page }) => {
  const preview = aTitlePreview("329865", "Arrival", { year: 2016, imdbId: "tt2543164" });
  await setupApp(page, {
    catalogs, titlePreview: { "329865": preview },
    recommendations: {
      items: [{ kind: "Movie", tmdbId: "329865", title: "Arrival", year: 2016, inLibrary: false, sources: ["library"] }],
    },
  });
  await page.route("**/api/proxy/api/discovery/releases?*", route => {
    const query = new URL(route.request().url()).searchParams;
    expect(Object.fromEntries(query)).toEqual({ title: "Arrival", tmdbId: "329865", imdbId: "tt2543164", year: "2016" });
    return route.fulfill({ json: { configured: true, releases: [release], failedTrackers: ["Archive"] } });
  });
  const grabs: unknown[] = [];
  await page.route("**/api/proxy/api/discovery/releases/release-1/grab", route => {
    grabs.push(route.request().postDataJSON());
    return route.fulfill({ status: 201, json: { downloadId: "download-1" } });
  });
  await page.goto("/recommendations");
  await page.getByRole("button", { name: "Details for Arrival" }).click();
  await page.getByRole("button", { name: "Find releases" }).click();
  const dialog = page.getByRole("dialog", { name: "Find releases" });
  await expect(dialog.getByText("Couldn’t search Archive.")).toBeVisible();
  await expect(dialog.getByText("Film Tracker · 1080p · 1.0 MB · 0 seeders")).toBeVisible();
  const destination = dialog.getByRole("combobox", { name: "Destination catalog" });
  await expect(destination.getByText("Movies", { exact: true })).toBeVisible();
  const submit = dialog.getByRole("button", { name: "Add to downloads" });
  await expect(submit).toBeDisabled();
  await dialog.getByRole("radio", { name: /Arrival.2016/ }).check();
  await submit.click();
  await expect(dialog).toBeHidden();
  expect(grabs).toEqual([{ catalogId: "movies" }]);
});

test("a movie detail explains how to connect its first source", async ({ page }) => {
  await setupApp(page, { detail: { m1: { ...movieDetail("m1", "Arrival"), imdbId: "tt2543164" } } });
  await page.route("**/api/proxy/api/discovery/releases?*", route => {
    expect(Object.fromEntries(new URL(route.request().url()).searchParams)).toEqual({ title: "Arrival", year: "2016", imdbId: "tt2543164" });
    return route.fulfill({ json: { configured: false, releases: [] } });
  });
  await page.goto("/movies/m1");
  await page.getByRole("button", { name: "Find releases" }).click();
  await expect(page.getByRole("link", { name: "Indexer settings" })).toHaveAttribute("href", "/settings?tab=indexers");
});

test("ordinary viewers have no release-search control", async ({ page }) => {
  await setupApp(page, { role: "user", detail: { m1: movieDetail("m1", "Arrival") } });
  await page.goto("/movies/m1");
  await expect(page.getByRole("heading", { name: "Arrival", exact: true })).toBeVisible();
  await expect(page.getByRole("button", { name: "Find releases" })).toHaveCount(0);
});
