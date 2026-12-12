import { defineConfig } from "@playwright/test";

const port = Number(process.env.PORT ?? 4175);
const live = process.env.LIVE_DOCS_URL;

export default defineConfig({
  testDir: "tests/e2e",
  fullyParallel: true,
  workers: process.env.CI ? 2 : 4,
  retries: process.env.CI ? 1 : 0,
  timeout: 90_000,
  expect: { timeout: 15_000 },
  reporter: process.env.CI ? [["list"], ["html", { open: "never" }]] : "list",
  use: {
    baseURL: live ? new URL(live).origin : `http://127.0.0.1:${port}`,
    channel: process.env.PW_CHANNEL ?? "chrome",
    headless: true,
    trace: "retain-on-failure",
    screenshot: "only-on-failure",
  },
  webServer: live ? undefined : {
    command: `MOCK_BFF=1 PORT=${port} node tests/serve.mjs`,
    url: `http://127.0.0.1:${port}/docs/en/`,
    reuseExistingServer: !process.env.CI,
    timeout: 30_000,
  },
});
