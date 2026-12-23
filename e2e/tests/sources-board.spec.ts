import { readFileSync } from "node:fs";
import { join } from "node:path";
import { expect, test, type Page } from "@playwright/test";

// The /sources list refresh script (src/JobRadar.Api/Scripts/sources-board.js) in a real browser. The suite can't
// sign in, so the page and the board fragments are served by page.route on a test origin, with the markup of
// _SourcesBoard and _SourceEditor; the server side of ?handler=Board is covered by SourcesPageTests. Local only:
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
