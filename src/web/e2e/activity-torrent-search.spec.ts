import { expect, test } from "@playwright/test";
import { setupApp } from "./support";

const release = {
  id: "series-release",
  title: "Léon & Mathilda S01E02 1080p",
  source: "Series Tracker",
  quality: "1080p",
  sizeBytes: 1048576,
  seeders: 4,
};

test("an administrator can search for a torrent from Activity and add it to a series catalog", async ({ page }) => {
  await setupApp(page, {
    catalogs: [
      { id: "series", name: "TV", type: "Series", online: true },
      { id: "movies", name: "Movies", type: "Movie", online: true },
      { id: "archive", name: "Archive", type: "Movie", online: true, readOnly: true },
      { id: "offline", name: "Offline", type: "Series", online: false },
      { id: "unanchored", name: "Unanchored", type: "Anime", online: true, unanchored: true },
    ],
  });
  const searches: Record<string, string>[] = [];
  await page.route("**/api/proxy/api/discovery/releases/search?*", route => {
    expect(route.request().method()).toBe("GET");
    searches.push(Object.fromEntries(new URL(route.request().url()).searchParams));
    return route.fulfill({ json: { configured: true, releases: [release], failedTrackers: ["Archive Tracker"] } });
  });
  const grabs: unknown[] = [];
  await page.route("**/api/proxy/api/discovery/releases/series-release/grab", route => {
    expect(route.request().method()).toBe("POST");
    grabs.push(route.request().postDataJSON());
    return route.fulfill({ status: 201, json: { downloadId: "series-download" } });
  });

  await page.goto("/activity");
  const actions = page.locator('[data-slot="card-action"]').filter({
    has: page.getByRole("button", { name: "Add torrent", exact: true }),
  });
  await actions.getByRole("button", { name: "Find torrents", exact: true }).click();
  const dialog = page.getByRole("dialog", { name: "Find torrents" });
  const search = dialog.getByRole("button", { name: "Search", exact: true });
  const query = dialog.getByLabel("Search query", { exact: true });
  await query.fill("   ");
  await expect(search).toBeDisabled();
  const submittedQuery = "Léon & Mathilda S01E02 + 1080p";
  await query.fill(`  ${submittedQuery}  `);
  await expect(search).toBeEnabled();
  expect(searches).toEqual([]);
  await search.click();

  const result = dialog.getByRole("radio", { name: release.title, exact: true });
  await expect(result).toBeVisible();
  expect(searches).toEqual([{ q: submittedQuery }]);
  await expect(dialog.getByText("Couldn’t search Archive Tracker.")).toBeVisible();
  await expect(dialog.getByText("Series Tracker · 1080p · 1.0 MB · 4 seeders")).toBeVisible();
  const submit = dialog.getByRole("button", { name: "Add to downloads" });
  await expect(submit).toBeDisabled();
  await result.check();
  await expect(submit).toBeDisabled();

  await dialog.getByRole("combobox", { name: "Destination catalog" }).click();
  const listbox = page.getByRole("listbox");
  await expect(listbox.getByRole("option")).toHaveCount(2);
  await listbox.getByRole("option", { name: "TV (Series)", exact: true }).click();
  await submit.click();
  await expect(dialog).toBeHidden();
  expect(grabs).toEqual([{ catalogId: "series" }]);
});

test("a viewer sees manual torrent intake on Activity without the indexer search action", async ({ page }) => {
  await setupApp(page, { role: "user" });
  await page.goto("/activity");
  await expect(page.getByRole("button", { name: "Add torrent", exact: true })).toBeVisible();
  await expect(page.getByRole("button", { name: "Find torrents", exact: true })).toHaveCount(0);
});
