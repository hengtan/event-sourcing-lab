import { defineConfig } from "@playwright/test";

const port = Number(process.env.PORT ?? 4180);
const base = process.env.DOCS_PATH ?? "/docs";

export default defineConfig({
  testDir: "tests/e2e",
  fullyParallel: false,
  workers: 1,
  retries: process.env.CI ? 1 : 0,
  timeout: 60_000,
  expect: { timeout: 15_000 },
  reporter: process.env.CI ? [["list"], ["html", { open: "never" }]] : "list",
  use: {
    baseURL: `http://localhost:${port}`,
    channel: "chrome",
    headless: true,
    trace: "retain-on-failure",
    screenshot: "only-on-failure",
  },
  webServer: {
    command: `PORT=${port} node tests/serve.mjs`,
    url: `http://localhost:${port}${base}/`,
    reuseExistingServer: true,
    timeout: 30_000,
  },
});
