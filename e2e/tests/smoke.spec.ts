import { expect, test } from "@playwright/test";

// Smoke: the API is up, its database answers, and one real route behaves. Read-only: it writes
// nothing, so it is safe against staging. No secrets: an invalid feedback link needs none.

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

test("a digest feedback link that isn't valid is refused with a small page, never cached", async ({ request }) => {
  const response = await request.get("/digest/feedback?token=not-a-valid-token");

  // 400 when the signing key is set (staging, production); 503 when it isn't (a local stack)
  expect([400, 503]).toContain(response.status());
  expect(response.headers()["content-type"]).toContain("text/html");
  expect(response.headers()["cache-control"]).toBe("no-store");
  const page = await response.text();
  expect(page).toContain("Feedback not recorded");
  expect(page).not.toContain("not-a-valid-token");
});

test("an unknown route is a 404", async ({ request }) => {
  const response = await request.get("/no-such-route");

  expect(response.status()).toBe(404);
});
