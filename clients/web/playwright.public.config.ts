import { defineConfig } from "@playwright/test";

export default defineConfig({
  testDir: "e2e-public",
  fullyParallel: false,
  workers: 1,
  timeout: 90_000,
  expect: { timeout: 20_000 },
  reporter: "list",
  use: {
    baseURL: process.env.LAB_URL ?? "https://lab.mocktstudio.com",
    channel: process.env.PW_CHANNEL ?? "chrome",
    headless: true,
    trace: "retain-on-failure",
    screenshot: "only-on-failure",
  },
});
