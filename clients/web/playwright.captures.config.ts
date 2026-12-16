import { defineConfig } from "@playwright/test";

const port = Number(process.env.LAB_CAPTURE_PORT ?? 5179);

export default defineConfig({
  testDir: "e2e-captures",
  testMatch: "*.capture.ts",
  fullyParallel: false,
  workers: 1,
  retries: 0,
  timeout: 120_000,
  expect: { timeout: 15_000 },
  reporter: "list",
  use: {
    baseURL: `http://localhost:${port}`,
    channel: process.env.PW_CHANNEL ?? "chrome",
    headless: true,
    trace: "retain-on-failure",
  },
  webServer: {
    command: `npx vite --port ${port} --strictPort`,
    url: `http://localhost:${port}`,
    env: { VITE_LAB_COMMERCE: "off" },
    reuseExistingServer: false,
    timeout: 60_000,
  },
});
