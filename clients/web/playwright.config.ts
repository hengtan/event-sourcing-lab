import { defineConfig } from "@playwright/test";

const preview = process.env.E2E_PREVIEW;
const port = Number(process.env.E2E_PORT ?? (preview ? 4173 : 5173));
const origin = `http://localhost:${port}`;

export default defineConfig({
  testDir: "e2e",
  fullyParallel: false,
  workers: 1,
  retries: process.env.CI ? 1 : 0,
  timeout: 60_000,
  expect: { timeout: 15_000 },
  reporter: process.env.CI ? [["list"], ["html", { open: "never" }]] : "list",
  use: {
    baseURL: origin,
    channel: "chrome",
    headless: true,
    trace: "retain-on-failure",
    screenshot: "only-on-failure",
  },
  webServer: {
    command: preview ? `npx vite preview --outDir ${preview}/dist --port ${port} --strictPort` : `npx vite --port ${port}`,
    url: origin,
    reuseExistingServer: true,
    timeout: 60_000,
  },
});
