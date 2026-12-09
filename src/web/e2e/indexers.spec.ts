import { expect, test } from "@playwright/test";
import type { IndexerSettings } from "../src/lib/media-server";
import { movieDetail, setupApp } from "./support";

test("an admin connects once, saves a named tracker selection and can switch to all trackers", async ({ page }) => {
  const url = "https://jackett.example/proxy";
  const trackers = [{ id: "archive", name: "Film Archive" }, { id: "indie", name: "Indie Cinema" }];
  let settings: IndexerSettings = { baseUrl: null, hasApiKey: false, all: true, selectedIds: [], legacyConfigured: true };
  const discoverKeys: (string | undefined)[] = [];
  const saves: unknown[] = [];
  await setupApp(page, { detail: { m1: movieDetail("m1", "Arrival") } });
  await page.route("**/api/proxy/api/settings/indexers", route => {
    if (route.request().method() === "PUT") {
      const request = route.request().postDataJSON();
      saves.push(request);
      settings = { ...settings, baseUrl: request.baseUrl, hasApiKey: true, all: request.all, selectedIds: request.selectedIds };
    }
    return route.fulfill({ json: settings });
  });
  await page.route("**/api/proxy/api/settings/indexers/discover", route => {
    const request = route.request().postDataJSON();
    expect(request.baseUrl).toBe(url);
    discoverKeys.push(request.apiKey);
    return route.fulfill({ json: { indexers: trackers } });
  });
  await page.route("**/api/proxy/api/discovery/releases?*", route => {
    const active = trackers.filter(tracker => settings.all || settings.selectedIds.includes(tracker.id));
    const releases = active.map(({ id, name }) => ({ id, title: `Arrival 2016 (${name})`, source: name }));
    return route.fulfill({ json: { configured: active.length > 0, releases, failedTrackers: [] } });
  });

  await page.goto("/settings");
  await page.getByRole("tab", { name: "Indexers" }).click();
  await expect(page).toHaveURL("/settings?tab=indexers");
  await expect(page.getByText("Movie searches use the Torznab feed in Hosty", { exact: false })).toBeVisible();
  await page.getByLabel("Jackett server URL").fill(url);
  await page.getByLabel("API key").fill("fixture-key");
  await page.getByRole("button", { name: "Test connection" }).click();
  await page.getByRole("radio", { name: "Choose trackers" }).check();
  await page.getByRole("checkbox", { name: "Indie Cinema" }).check();
  const save = page.getByRole("button", { name: "Save", exact: true });
  await save.click();
  await expect(save).toBeDisabled();
  expect(saves).toEqual([{ baseUrl: url, apiKey: "fixture-key", all: false, selectedIds: ["indie"] }]);

  await page.goto("/movies/m1");
  await page.getByRole("button", { name: "Find releases" }).click();
  const dialog = page.getByRole("dialog", { name: "Find releases" });
  await expect(dialog.getByRole("radio", { name: /Indie Cinema/ })).toBeVisible();
  await expect(dialog.getByRole("radio")).toHaveCount(1);

  await page.goto("/settings?tab=indexers");
  await expect(page.getByLabel("API key")).toHaveValue("");
  await expect(page.getByRole("checkbox", { name: "Indie Cinema" })).toBeChecked();
  await expect(page.getByRole("checkbox", { name: "Film Archive" })).not.toBeChecked();
  await page.getByRole("checkbox", { name: "Indie Cinema" }).uncheck();
  await expect(page.getByText("With no trackers selected, release search is disabled.")).toBeVisible();
  await save.click();
  await expect(save).toBeDisabled();
  expect(saves.at(-1)).toEqual({ baseUrl: url, all: false, selectedIds: [] });
  await page.getByRole("radio", { name: /All configured trackers/ }).check();
  await save.click();
  await expect(save).toBeDisabled();
  expect(saves.at(-1)).toEqual({ baseUrl: url, all: true, selectedIds: [] });

  trackers.push({ id: "classic", name: "Classic Cinema" });
  await page.getByRole("button", { name: "Refresh trackers" }).click();
  await expect(page.getByText("3 configured trackers")).toBeVisible();
  expect(discoverKeys[0]).toBe("fixture-key");
  expect(discoverKeys.slice(1).every(key => key === undefined)).toBe(true);
  await page.goto("/movies/m1");
  await page.getByRole("button", { name: "Find releases" }).click();
  await expect(dialog.getByRole("radio")).toHaveCount(3);
  await expect(dialog.getByRole("radio", { name: /Classic Cinema/ })).toBeVisible();
});

test("changing the Jackett server requires a new key and a successful connection test", async ({ page }) => {
  await setupApp(page);
  await page.route("**/api/proxy/api/settings/indexers", route => route.fulfill({ json: {
    baseUrl: "https://old.example/", hasApiKey: true, all: true, selectedIds: [], legacyConfigured: false,
  } }));
  await page.route("**/api/proxy/api/settings/indexers/discover", route => {
    const request = route.request().postDataJSON();
    if (request.baseUrl === "https://old.example/") return route.fulfill({ json: { indexers: [] } });
    expect(request).toEqual({ baseUrl: "https://new.example/", apiKey: "invalid-fixture-key" });
    return route.fulfill({ status: 502, json: { detail: "Jackett denied access." } });
  });
  await page.goto("/settings?tab=indexers");
  await page.getByLabel("Jackett server URL").fill("https://new.example/");
  const testConnection = page.getByRole("button", { name: "Test connection" });
  await expect(testConnection).toBeDisabled();
  await page.getByLabel("API key").fill("invalid-fixture-key");
  await testConnection.click();
  await expect(page.getByRole("alert").filter({ hasText: "Jackett denied access." })).toBeVisible();
  await expect(page.getByRole("button", { name: "Save", exact: true })).toBeDisabled();
});

test("a viewer opening the indexer settings URL sees general settings", async ({ page }) => {
  await setupApp(page, { role: "user" });
  const calls: string[] = [];
  page.on("request", request => {
    if (request.url().includes("/api/settings/indexers")) calls.push(request.url());
  });
  await page.goto("/settings?tab=indexers");
  await expect(page.getByRole("tab", { name: "General" })).toHaveAttribute("aria-selected", "true");
  await expect(page.getByRole("tab", { name: "Indexers" })).toHaveCount(0);
  await expect(page.getByLabel("API key")).toHaveCount(0);
  expect(calls).toEqual([]);
});
