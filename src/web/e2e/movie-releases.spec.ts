import { expect, test } from "@playwright/test";
import { aTitlePreview, movieDetail, setupApp } from "./support";

const release = { id: "release-1", title: "Arrival.2016.1080p", source: "Film Tracker", quality: "1080p", sizeBytes: 1048576, seeders: 0 };
const catalogs = [
  { id: "series", name: "TV", type: "Series", online: true },
  { id: "archive", name: "Archive", type: "Movie", online: true, readOnly: true },
  { id: "movies", name: "Movies", type: "Movie", online: true },
];

test("an operator can open the tracker page, choose a release, and add it to a writable movie catalog", async ({ page, context }) => {
  const preview = aTitlePreview("329865", "Arrival", { year: 2016, imdbId: "tt2543164" });
  const detailsUrl = "https://tracker.example/torrents/arrival";
  const plainRelease = { ...release, id: "release-2", title: "Arrival.2016.720p", quality: "720p" };
  await setupApp(page, {
    catalogs, titlePreview: { "329865": preview },
    recommendations: {
      items: [{ kind: "Movie", tmdbId: "329865", title: "Arrival", year: 2016, inLibrary: false, sources: ["library"] }],
    },
  });
  await page.route("**/api/proxy/api/discovery/releases?*", route => {
    const query = new URL(route.request().url()).searchParams;
    expect(Object.fromEntries(query)).toEqual({ title: "Arrival", tmdbId: "329865", imdbId: "tt2543164", year: "2016" });
    return route.fulfill({
      json: { configured: true, releases: [{ ...release, detailsUrl }, plainRelease], failedTrackers: ["Archive"] },
    });
  });
  await context.route(detailsUrl, route => route.fulfill({ body: "Arrival tracker page" }));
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
  const plainTitle = dialog.getByText(plainRelease.title, { exact: true });
  const plainRadio = dialog.getByRole("radio", { name: plainRelease.title, exact: true });
  await expect(dialog.getByRole("link", { name: plainRelease.title })).toHaveCount(0);
  await plainTitle.click();
  await expect(plainRadio).toBeChecked();

  const linkedRadio = dialog.getByRole("radio", { name: release.title, exact: true });
  const trackerLink = dialog.getByRole("link", { name: release.title, exact: true });
  const [trackerPage] = await Promise.all([context.waitForEvent("page"), trackerLink.click()]);
  await expect(trackerPage).toHaveURL(detailsUrl);
  await trackerPage.close();
  await expect(plainRadio).toBeChecked();
  await expect(linkedRadio).not.toBeChecked();

  await dialog.getByText("Film Tracker · 1080p · 1.0 MB · 0 seeders").click();
  await expect(linkedRadio).toBeChecked();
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
