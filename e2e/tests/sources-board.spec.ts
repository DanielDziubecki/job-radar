import { readFileSync } from "node:fs";
import { join } from "node:path";
import { expect, test, type Page } from "@playwright/test";

// The /sources list refresh script (src/JobRadar.Api/Scripts/sources-board.js) in a real browser. The suite can't
// sign in, so the page and the board fragments are served by page.route on a test origin, with the markup of
// _SourcesBoard and _SourceEditor; the server side of ?handler=Board is covered by SourcesPageTests. The Board setup
// tests below load the real sources.css too, since CSS rules decide whether the setup button shows. Local only:
// the deploy step against staging installs no browser.

const baseURL = process.env.E2E_BASE_URL ?? "";
const isLocal = ["127.0.0.1", "localhost"].includes(new URL(baseURL).hostname);
const origin = "http://sources-board.test";
const boardUrl = "/sources?handler=Board";
const script = readFileSync(join(__dirname, "..", "..", "src", "JobRadar.Api", "Scripts", "sources-board.js"), "utf8");

function board(pending: boolean, state: string): string {
  return `<section class="board" aria-labelledby="board-title" data-run-pending="${pending}" data-board-url="${boardUrl}">
  <h2 class="board-head" id="board-title">Sources (1)</h2>
  <ul class="source-list"><li class="source"><h3 class="source-name">Fictional board</h3><p class="fetch">${state}</p></li></ul>
</section>`;
}

function page(pending: boolean): string {
  return `<!doctype html><html><head><title>Sources</title></head><body><main id="main">
${board(pending, "Running…")}
<form method="post" action="/sources" id="editor"><input name="Name" id="name"><textarea name="Filter" id="filter"></textarea></form>
</main><script>${script}</script></body></html>`;
}

/** Serves the page and answers each board request with the next of `answers`; returns the board request count. */
async function serve(browserPage: Page, pending: boolean, answers: { status: number; body?: string; location?: string }[]) {
  const requests = { count: 0 };
  await browserPage.route(`${origin}/**`, async (route) => {
    const url = new URL(route.request().url());
    if (url.pathname === "/sources" && url.searchParams.get("handler") === "Board") {
      const answer = answers[Math.min(requests.count, answers.length - 1)];
      requests.count++;
      await route.fulfill({
        status: answer.status,
        contentType: "text/html; charset=utf-8",
        headers: answer.location ? { location: answer.location } : {},
        body: answer.body ?? "",
      });
      return;
    }
    if (url.pathname === "/sources") {
      await route.fulfill({ status: 200, contentType: "text/html; charset=utf-8", body: page(pending) });
      return;
    }
    await route.fulfill({ status: 404, body: "" });
  });
  await browserPage.clock.install();
  await browserPage.goto(`${origin}/sources`);
  await browserPage.evaluate(() => ((window as unknown as { marker: string }).marker = "same page"));
  return requests;
}

test.describe("the /sources list refresh", () => {
  test.skip(!isLocal, "the browser runs only against the local stack; the staging step installs none");

  test("a pending run swaps only the list after 5 s and keeps the typed form values and focus", async ({ page }) => {
    const requests = await serve(page, true, [{ status: 200, body: board(false, "Never fetched") }]);
    await page.fill("#name", "Fictional typed name");
    await page.fill("#filter", "remote only, B2B");
    await page.focus("#filter");

    await page.clock.runFor(5_000);

    await expect(page.locator("section.board .fetch")).toHaveText("Never fetched");
    expect(requests.count).toBe(1);
    await expect(page.locator("section.board")).toHaveAttribute("data-run-pending", "false");
    await expect(page.locator("#name")).toHaveValue("Fictional typed name");
    await expect(page.locator("#filter")).toHaveValue("remote only, B2B");
    expect(await page.evaluate(() => document.activeElement?.id)).toBe("filter");
    expect(page.url()).toBe(`${origin}/sources`);
    expect(await page.evaluate(() => (window as unknown as { marker?: string }).marker)).toBe("same page");
  });

  test("a fragment with no pending run stops the polling", async ({ page }) => {
    const requests = await serve(page, true, [{ status: 200, body: board(false, "Never fetched") }]);
    await page.clock.runFor(5_000);
    await expect(page.locator("section.board .fetch")).toHaveText("Never fetched");

    await page.clock.runFor(10_000);

    expect(requests.count).toBe(1);
  });

  test("a still-pending fragment keeps polling", async ({ page }) => {
    const requests = await serve(page, true, [
      { status: 200, body: board(true, "Running… again") },
      { status: 200, body: board(false, "Never fetched") },
    ]);
    await page.clock.runFor(5_000);
    await expect(page.locator("section.board .fetch")).toHaveText("Running… again");

    await page.clock.runFor(5_000);

    await expect(page.locator("section.board .fetch")).toHaveText("Never fetched");
    expect(requests.count).toBe(2);
  });

  for (const answer of [
    { status: 302, location: "/signin?ReturnUrl=%2Fsources" },
    { status: 500, body: "<section class=\"board\" data-run-pending=\"false\">error</section>" },
  ]) {
    test(`a ${answer.status} answer stops the polling and leaves the list and the form`, async ({ page }) => {
      const requests = await serve(page, true, [answer, { status: 200, body: board(false, "Never fetched") }]);
      await page.fill("#name", "Fictional typed name");
      await page.clock.runFor(5_000);
      await expect.poll(() => requests.count).toBe(1);

      await page.clock.runFor(10_000);

      expect(requests.count).toBe(1);
      await expect(page.locator("section.board .fetch")).toHaveText("Running…");
      await expect(page.locator("#name")).toHaveValue("Fictional typed name");
      expect(page.url()).toBe(`${origin}/sources`);
    });
  }

  test("a page with no pending run makes no board request", async ({ page }) => {
    const requests = await serve(page, false, [{ status: 200, body: board(false, "Never fetched") }]);

    await page.clock.runFor(15_000);

    expect(requests.count).toBe(0);
  });
});

// The Board setup button on a fresh add-source editor (#352, #353). Its visibility is decided by CSS :has() rules, so
// this page inlines the real tokens.css, base.css and sources.css (in Stylesheets.Compose's order) and the real
// sources-check.js; only the markup is a copy, of src/JobRadar.Api/Pages/_SourceEditor.cshtml for a new source with one
// saved filter: the setup button sits in .editor-foot .form-actions, a sibling of .new-filter, not inside it.
const setupOrigin = "http://sources-board-setup.test";
const styles = join(__dirname, "..", "..", "src", "JobRadar.Api", "Styles");
const css = ["tokens.css", "base.css", "sources.css"].map((file) => readFileSync(join(styles, file), "utf8")).join("\n");
const checkScript = readFileSync(join(__dirname, "..", "..", "src", "JobRadar.Api", "Scripts", "sources-check.js"), "utf8");
const savedFilterId = "7";
const setupLabel = "Ustaw i odczytaj próbnie";

function editorPage(): string {
  return `<!doctype html><html lang="pl"><head><meta charset="utf-8"><title>Źródła</title><style>${css}</style></head><body>
<main id="main"><div class="sources-page">
<form class="source-form" id="editor" method="post" action="/sources" data-timeout-ms="30000" data-msg-checking="Sprawdzam…">
  <input name="__RequestVerificationToken" type="hidden" value="test-antiforgery">
  <div class="panel">
    <div class="form-head"><h2 class="form-title">Dodaj źródło</h2><span class="panel-label">Nowe źródło</span></div>
    <fieldset class="kind">
      <legend>Portal</legend>
      <div class="kind-options">
        <label><input type="radio" name="Website" value="JustJoinIt" required><span>justjoin.it</span></label>
        <label><input type="radio" name="Website" value="NoFluffJobs" required><span>No Fluff Jobs</span></label>
        <label><input type="radio" name="Website" value="Board" checked required><span>Portal z ofertami (po adresie)</span></label>
      </div>
    </fieldset>
    <div class="input-row">
      <label class="input-label" for="name">Nazwa</label>
      <input class="field input-name" id="name" name="Name" type="text" required>
    </div>
    <div class="input-row address-row">
      <label class="input-label" for="address">Adres portalu</label>
      <input class="field input-address" id="address" name="Address" type="url" inputmode="url">
      <p class="hint" id="address-hint">Adres strony z listą ofert.</p>
    </div>
    <fieldset class="filter-choice">
      <legend>Filtr</legend>
      <p class="choice-group">Zapisane filtry · 1</p>
      <div class="choice-list">
        <label class="choice">
          <input type="radio" name="FilterChoice" value="${savedFilterId}" aria-describedby="choice-${savedFilterId}-users">
          <span class="choice-card">
            <span class="choice-ring" aria-hidden="true"></span>
            <span class="choice-name">Zdalnie B2B</span>
            <span class="choice-users" id="choice-${savedFilterId}-users"><span class="unused">Nieużywany</span></span>
            <span class="choice-preview"><span class="filter-quote">tylko zdalnie, B2B</span></span>
          </span>
        </label>
      </div>
      <div class="choice-specials">
        <label class="choice">
          <input type="radio" name="FilterChoice" value="new" id="choice-new" checked aria-describedby="choice-new-hint">
          <span class="choice-card">
            <span class="choice-ring" aria-hidden="true"></span>
            <span class="choice-name choice-icon">Nowy filtr</span>
            <span class="choice-users" id="choice-new-hint">Napisz go tutaj; zostanie zapisany do ponownego użycia.</span>
          </span>
        </label>
        <label class="choice">
          <input type="radio" name="FilterChoice" value="none" aria-describedby="choice-none-hint">
          <span class="choice-card">
            <span class="choice-ring" aria-hidden="true"></span>
            <span class="choice-name choice-icon">Bez filtra</span>
            <span class="choice-users" id="choice-none-hint">Czytaj cały portal.</span>
          </span>
        </label>
      </div>
      <div class="new-filter">
        <div class="input-row">
          <label class="input-label" for="filter-name">Nazwa filtra</label>
          <input class="field" id="filter-name" name="FilterName" type="text">
        </div>
        <div class="input-row">
          <label class="input-label" for="filter">Czego szukasz</label>
          <textarea class="field input-filter" id="filter" name="Filter" rows="3"></textarea>
          <div class="check-row">
            <button class="btn btn-quiet" type="submit" formaction="/sources?handler=Check" data-check aria-describedby="check-region">Sprawdź filtr</button>
          </div>
        </div>
        <div class="check-region" id="check-region" aria-live="polite"></div>
      </div>
      <div class="picked-note"><p>Już sprawdzony, nie trzeba sprawdzać ponownie.</p></div>
    </fieldset>
    <div class="switches">
      <div class="switch-row"><label class="switch"><input type="checkbox" name="Enabled" value="true" checked><span class="switch-track" aria-hidden="true"></span></label></div>
    </div>
    <div class="editor-foot">
      <div class="setup-hint" id="setup-hint"><p>Radar ustala, jak czytać portal, odczytuje kilka ofert i je pokazuje.</p></div>
      <span class="count count-site">Nowe źródło</span>
      <span class="count count-board">Portal zapisuje się dopiero po odczycie próbnym</span>
      <div class="form-actions">
        <button class="btn btn-primary btn-setup" type="submit" formaction="/sources?handler=Check" aria-describedby="setup-hint">${setupLabel}</button>
        <button class="btn btn-primary btn-add" type="submit">Dodaj źródło</button>
      </div>
    </div>
  </div>
</form>
<script>${checkScript}</script>
</div></main></body></html>`;
}

/** Serves the editor page and records every POST to /sources?handler=Check (its fragment header and form body). */
async function openEditor(browserPage: Page) {
  const checks: { header: string | undefined; body: string }[] = [];
  await browserPage.route(`${setupOrigin}/**`, async (route) => {
    const request = route.request();
    const url = new URL(request.url());
    if (request.method() === "GET" && url.pathname === "/sources") {
      await route.fulfill({ status: 200, contentType: "text/html; charset=utf-8", body: editorPage() });
      return;
    }
    if (request.method() === "POST" && url.pathname === "/sources" && url.searchParams.get("handler") === "Check") {
      checks.push({ header: request.headers()["jobradar-fragment"], body: request.postData() ?? "" });
      await route.fulfill({ status: 200, contentType: "text/html; charset=utf-8", body: "<html><body>preview</body></html>" });
      return;
    }
    await route.fulfill({ status: 404, body: "" });
  });
  await browserPage.goto(`${setupOrigin}/sources`);
  return checks;
}

const setupButton = (browserPage: Page) => browserPage.getByRole("button", { name: setupLabel });
const choice = (browserPage: Page, value: string) => browserPage.locator(`input[name="FilterChoice"][value="${value}"]`);
const choiceCard = (browserPage: Page, value: string) =>
  // The radio is a transparent overlay of its card (sources.css), so the whole label.choice is what the owner clicks.
  browserPage.locator(`label.choice:has(input[name="FilterChoice"][value="${value}"])`);

const choices = [
  { label: "Nowy filtr", value: "new" },
  { label: "the saved filter", value: savedFilterId },
  { label: "Bez filtra", value: "none" },
];

test.describe("the /sources Board setup button", () => {
  test.skip(!isLocal, "the browser runs only against the local stack; the staging step installs none");

  test("a fresh editor has Board checked, the address shown and the setup button visible and enabled", async ({ page }) => {
    await openEditor(page);

    await expect(page.locator('input[name="Website"][value="Board"]')).toBeChecked();
    await expect(page.locator("#address")).toBeVisible();
    await expect(setupButton(page)).toBeVisible();
    await expect(setupButton(page)).toBeEnabled();
  });

  test("the setup button stays visible and enabled whichever filter choice is picked", async ({ page }) => {
    await openEditor(page);

    for (const picked of choices) {
      await choiceCard(page, picked.value).click();

      await expect(choice(page, picked.value), picked.label).toBeChecked();
      await expect(setupButton(page), picked.label).toBeVisible();
      await expect(setupButton(page), picked.label).toBeEnabled();
      if (picked.value === "new") {
        await expect(page.locator(".new-filter"), picked.label).toBeVisible();
      } else {
        await expect(page.locator(".new-filter"), picked.label).toBeHidden();
      }
    }
  });

  for (const picked of choices) {
    test(`the setup with ${picked.label} posts Website=Board and FilterChoice=${picked.value} as a full form post`, async ({ page }) => {
      const checks = await openEditor(page);
      await page.fill("#name", "Fikcyjny portal");
      await page.fill("#address", "https://board.example.test/jobs");
      await choiceCard(page, picked.value).click();
      if (picked.value === "new") {
        await page.fill("#filter", "tylko zdalnie, B2B");
      }

      await setupButton(page).click();

      await expect.poll(() => checks.length).toBe(1);
      await expect(page.locator("body")).toHaveText("preview");
      expect(checks).toHaveLength(1);
      expect(checks[0].header).toBeUndefined();
      const posted = new URLSearchParams(checks[0].body);
      expect(posted.get("Website")).toBe("Board");
      expect(posted.get("FilterChoice")).toBe(picked.value);
      expect(posted.get("Address")).toBe("https://board.example.test/jobs");
      if (picked.value === "new") {
        expect(posted.get("Filter")).toBe("tylko zdalnie, B2B");
      }
    });
  }
});
