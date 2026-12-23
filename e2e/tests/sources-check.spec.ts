import { readFileSync } from "node:fs";
import { join } from "node:path";
import { expect, test, type Page, type Route } from "@playwright/test";

// The /sources 'Check filter' script (src/JobRadar.Api/Scripts/sources-check.js) in a real browser. The local stack
// can't sign in (synthetic Google client), so the page is a routed test page with the same hooks the real editor has
// (SourcesPageTests asserts them on the real page) and the real script; the Check replies are faked.
// Local only, like sources-board.spec.ts: the deploy step against staging installs no browser.

const baseURL = process.env.E2E_BASE_URL ?? "";
const isLocal = ["127.0.0.1", "localhost"].includes(new URL(baseURL).hostname);
const origin = "https://sources-check.test";
const script = readFileSync(join(__dirname, "..", "..", "src", "JobRadar.Api", "Scripts", "sources-check.js"), "utf8");

const msg = {
  checking: "Checking your filter…",
  failed: "The filter could not be checked.",
  timeout: "The check took too long.",
  changed: "The text changed since the check.",
};

function testPage(timeoutMs: number): string {
  return `<!doctype html><html lang="en"><head><meta charset="utf-8"><title>Sources</title></head><body>
<div style="height:1500px">above the form</div>
<form class="source-form" id="editor" method="post" action="/sources" data-timeout-ms="${timeoutMs}"
  data-msg-checking="${msg.checking}" data-msg-failed="${msg.failed}" data-msg-timeout="${msg.timeout}" data-msg-changed="${msg.changed}">
  <input name="__RequestVerificationToken" type="hidden" value="test-antiforgery">
  <label><input type="radio" name="Website" value="JustJoinIt" checked>justjoin.it</label>
  <label for="name">Name</label><input id="name" name="Name" type="text">
  <label for="filter">What you want</label><textarea id="filter" name="Filter" rows="3"></textarea>
  <div class="check-row"><button class="btn btn-quiet" type="submit" formaction="/sources?handler=Check" data-check aria-describedby="check-region">Check filter</button></div>
  <div class="check-region" id="check-region" aria-live="polite"></div>
  <input type="checkbox" name="Enabled" value="true" checked>
  <button class="btn btn-primary" id="save" type="submit">Add source</button>
</form>
<div style="height:1500px">below the form</div>
<script>${script}</script>
</body></html>`;
}

const fragment = `<div class="check-region" id="check-region" aria-live="polite">
  <input type="hidden" name="CheckedFilter" value="only remote">
  <input type="hidden" name="Criteria" value='{"criteria":[{"id":"c1","kind":"WorkMode","description":"Remote only"}]}'>
  <section class="reading" aria-labelledby="reading-title">
    <h3 class="reading-title" id="reading-title">The radar read <em>1 criterion</em></h3>
    <ol class="criteria"><li><span class="desc">Remote only</span><span class="aspect">Work mode</span></li></ol>
  </section>
</div>`;

type CheckReply = "fragment" | "500" | "abort" | "never";

interface Setup {
  checks: { header: string | undefined; body: string }[];
  saves: string[];
}

async function openTestPage(page: Page, reply: CheckReply, { delayMs = 1000, timeoutMs = 30000 } = {}): Promise<Setup> {
  const setup: Setup = { checks: [], saves: [] };
  await page.route(`${origin}/**`, async (route: Route) => {
    const request = route.request();
    const url = new URL(request.url());
    if (request.method() === "GET" && url.pathname === "/sources") {
      await route.fulfill({ status: 200, contentType: "text/html; charset=utf-8", body: testPage(timeoutMs) });
      return;
    }
    if (request.method() === "POST" && url.pathname === "/sources" && url.searchParams.get("handler") === "Check") {
      setup.checks.push({ header: request.headers()["jobradar-fragment"], body: request.postData() ?? "" });
      if (reply === "never") {
        return; // never answered: the script's own time-out has to end it
      }
      await new Promise((resolve) => setTimeout(resolve, delayMs));
      if (reply === "abort") {
        await route.abort("connectionreset");
      } else if (reply === "500") {
        await route.fulfill({ status: 500, contentType: "text/html", body: "<html><body>Server error</body></html>" });
      } else {
        await route.fulfill({ status: 200, contentType: "text/html; charset=utf-8", body: fragment });
      }
      return;
    }
    if (request.method() === "POST" && url.pathname === "/sources") {
      setup.saves.push(request.postData() ?? "");
      await route.fulfill({ status: 200, contentType: "text/html", body: "<html><body>saved</body></html>" });
      return;
    }
    await route.fulfill({ status: 404, body: "" });
  });
  await page.goto(`${origin}/sources`);
  return setup;
}

const checkButton = (page: Page) => page.locator("button[data-check]");
const region = (page: Page) => page.locator("#check-region");

test.skip(!isLocal, "the browser runs only against the local stack; the staging step installs none");

test("a slow check shows the checking state at once, sends one call and swaps only the region", async ({ page }) => {
  const setup = await openTestPage(page, "fragment", { delayMs: 1000 });
  await page.fill("#name", "Remote B2B");
  await page.fill("#filter", "only remote");
  await checkButton(page).scrollIntoViewIfNeeded();

  await checkButton(page).click();
  const scrollY = await page.evaluate(() => window.scrollY);
  await expect(checkButton(page)).toBeDisabled();
  await expect(checkButton(page)).toHaveAttribute("aria-busy", "true");
  await expect(region(page)).toContainText(msg.checking);
  await page.evaluate(() => (document.querySelector("button[data-check]") as HTMLButtonElement).click());
  await checkButton(page).click({ force: true });

  await expect(region(page).locator(".desc")).toHaveText("Remote only");
  await expect(checkButton(page)).toBeEnabled();
  await expect(checkButton(page)).not.toHaveAttribute("aria-busy", "true");
  expect(setup.checks).toHaveLength(1);
  expect(setup.checks[0].header).toBe("check");
  expect(setup.checks[0].body).toContain("test-antiforgery");
  await expect(page.locator("#name")).toHaveValue("Remote B2B");
  await expect(page.locator("#filter")).toHaveValue("only remote");
  expect(await page.evaluate(() => window.scrollY)).toBe(scrollY);
  expect(await page.evaluate(() => document.activeElement?.hasAttribute("data-check"))).toBe(true);
  await expect(page.locator("#editor")).toHaveCount(1);
  await expect(region(page).locator('input[name="Criteria"]')).toHaveCount(1);
});

for (const reply of ["500", "abort"] as const) {
  test(`a check answered with ${reply} shows the failed message and keeps the text`, async ({ page }) => {
    await openTestPage(page, reply, { delayMs: 100 });
    await page.fill("#name", "Remote B2B");
    await page.fill("#filter", "only remote");

    await checkButton(page).click();

    await expect(region(page)).toContainText(msg.failed);
    await expect(checkButton(page)).toBeEnabled();
    await expect(page.locator("#name")).toHaveValue("Remote B2B");
    await expect(page.locator("#filter")).toHaveValue("only remote");
    await expect(region(page).locator('input[name="Criteria"]')).toHaveCount(0);
  });
}

test("a check that never answers shows the timed-out message after data-timeout-ms", async ({ page }) => {
  await openTestPage(page, "never", { timeoutMs: 500 });
  await page.fill("#name", "Remote B2B");
  await page.fill("#filter", "only remote");

  await checkButton(page).click();

  await expect(region(page)).toContainText(msg.timeout, { timeout: 5000 });
  await expect(checkButton(page)).toBeEnabled();
  await expect(page.locator("#filter")).toHaveValue("only remote");
});

test("editing the filter after a check drops its criteria, so a confirm posts none", async ({ page }) => {
  const setup = await openTestPage(page, "fragment", { delayMs: 50 });
  await page.fill("#name", "Remote B2B");
  await page.fill("#filter", "only remote");
  await checkButton(page).click();
  await expect(region(page).locator('input[name="Criteria"]')).toHaveCount(1);

  await page.fill("#filter", "only remote and senior");

  await expect(region(page).locator('input[name="Criteria"], input[name="CheckedFilter"], .criteria')).toHaveCount(0);
  await expect(region(page)).toContainText(msg.changed);
  await page.click("#save");
  await expect.poll(() => setup.saves.length).toBe(1);
  const posted = new URLSearchParams(setup.saves[0]);
  expect(posted.get("Filter")).toBe("only remote and senior");
  expect(posted.has("Criteria")).toBe(false);
  expect(posted.has("CheckedFilter")).toBe(false);
});

test("editing the filter while a check is pending keeps the late reply's criteria out", async ({ page }) => {
  await openTestPage(page, "fragment", { delayMs: 800 });
  await page.fill("#name", "Remote B2B");
  await page.fill("#filter", "only remote");
  await checkButton(page).click();
  await expect(checkButton(page)).toBeDisabled();

  await page.fill("#filter", "only remote and senior");

  await expect(checkButton(page)).toBeEnabled({ timeout: 5000 });
  await expect(region(page)).toContainText(msg.changed);
  await expect(region(page).locator('input[name="Criteria"], input[name="CheckedFilter"], .criteria')).toHaveCount(0);
});
