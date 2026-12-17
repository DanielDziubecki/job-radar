import { defineConfig } from "@playwright/test";

// The smoke suite runs against an API that is already running: the local stack (scripts/e2e.sh) or
// staging (the factory's deploy step). It uses Playwright's request fixture only, so no browser is
// installed or started.
// The factory's sandbox reaches staging only through its allowlist proxy (HTTPS_PROXY); elsewhere there is none.
const proxyServer = process.env.HTTPS_PROXY ?? process.env.https_proxy;

const baseURL = process.env.E2E_BASE_URL;
if (!baseURL || !/^https?:\/\/[^\s/?#]+$/.test(baseURL)) {
  throw new Error("set E2E_BASE_URL to the API's origin, e.g. http://127.0.0.1:5080 (no path)");
}

export default defineConfig({
  testDir: "./tests",
  fullyParallel: false,
  forbidOnly: true,
  retries: 0,
  workers: 1,
  timeout: 30_000,
  reporter: [["list"]],
  use: {
    baseURL,
    extraHTTPHeaders: { "User-Agent": "job-radar-e2e" },
    proxy: proxyServer ? { server: proxyServer, bypass: process.env.NO_PROXY ?? process.env.no_proxy } : undefined,
  },
});
