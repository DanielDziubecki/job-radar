import { expect, test } from "@playwright/test";

// Smoke: the API is up, its database answers, and the sign-in wall holds. Read-only and signed out: it writes
// nothing and needs no secrets, so it is safe against staging. Every request except /health follows no redirects
// (maxRedirects 0), so a redirect to sign-in is seen, never followed to Google.

const baseURL = process.env.E2E_BASE_URL ?? "";
const isLocal = ["127.0.0.1", "localhost"].includes(new URL(baseURL).hostname);

/** Asserts a redirect whose Location, resolved against the base URL, is the same origin's /signin. */
function expectSignInRedirect(status: number, location: string | undefined) {
  expect(status).toBeGreaterThanOrEqual(300);
  expect(status).toBeLessThan(400);
  expect(location).toBeDefined();
  const target = new URL(location ?? "", baseURL);
  expect(target.origin).toBe(new URL(baseURL).origin);
  expect(target.pathname).toBe("/signin");
}

test("GET /health is healthy, with the database check, and leaks no details", async ({ request }) => {
  const response = await request.get("/health");

  expect(response.status()).toBe(200);
  expect(response.headers()["content-type"]).toContain("application/json");
  const body = await response.json();
  expect(body.status).toBe("Healthy");
  expect(Object.values(body.checks).length).toBeGreaterThan(0);
  expect(Object.values(body.checks).every((s) => s === "Healthy")).toBe(true);
  // only status names: no descriptions, exceptions or connection details
  expect(JSON.stringify(body)).not.toMatch(/Host=|Password=|Exception/i);
});

test("a digest feedback link signed out is 401, never redirected and never cached", async ({ request }) => {
  const response = await request.get("/digest/feedback?token=not-a-valid-token", { maxRedirects: 0 });

  // signed out, the sign-in wall answers first; signed in, a tampered token answers 400, a missing signing key 503,
  // and a valid token a confirmation page that writes nothing (the private-data guard doesn't apply to ratings)
  expect(response.status()).toBe(401);
  expect(response.headers()["location"]).toBeUndefined();
  expect(response.headers()["cache-control"]).toBe("no-store");
});

test("a rating POST signed out is 401, never redirected, never cached and writes nothing", async ({ request }) => {
  const response = await request.post("/digests/items/1/rating", { form: { vote: "up" }, maxRedirects: 0 });

  // the sign-in wall answers before antiforgery or the database, so this is safe against staging
  expect(response.status()).toBe(401);
  expect(response.headers()["location"]).toBeUndefined();
  expect(response.headers()["cache-control"]).toBe("no-store");
});

for (const path of ["/", "/no-such-route"]) {
  test(`GET ${path} signed out redirects to /signin`, async ({ request }) => {
    const response = await request.get(path, { maxRedirects: 0 });

    expectSignInRedirect(response.status(), response.headers()["location"]);
    expect(response.headers()["cache-control"]).toBe("no-store");
  });
}

test("GET /signin redirects to Google with an https callback (staging only)", async ({ request }) => {
  test.skip(isLocal, "the local stack has a synthetic Google client: nothing requests /signin locally");

  const response = await request.get("/signin", { maxRedirects: 0 });

  expect(response.status()).toBeGreaterThanOrEqual(300);
  expect(response.status()).toBeLessThan(400);
  const location = new URL(response.headers()["location"] ?? "");
  expect(location.host).toBe("accounts.google.com");
  const redirectUri = location.searchParams.get("redirect_uri") ?? "";
  expect(redirectUri.startsWith("https://")).toBe(true);
  expect(redirectUri.endsWith("/signin-oidc")).toBe(true);
});
