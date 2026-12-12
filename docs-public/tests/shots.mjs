import { chromium } from "@playwright/test";
import { mkdirSync } from "node:fs";
import { join } from "node:path";

const URL_BASE = process.env.SHOT_URL ?? "http://127.0.0.1:4173/docs/";
const OUT = process.env.SHOT_OUT ?? "/tmp/docs-shots";
mkdirSync(OUT, { recursive: true });
const jobs = JSON.parse(process.argv[2] ?? "[]");
const browser = await chromium.launch({ channel: "chrome" });
for (const j of jobs) {
  const { path, theme = "light", w = 1440, h = 900, name, full = false, action } = j;
  const ctx = await browser.newContext({ viewport: { width: w, height: h }, deviceScaleFactor: 1, colorScheme: theme, reducedMotion: "reduce" });
  await ctx.addInitScript((t) => { try { localStorage.setItem("ls_docs_theme", t); } catch (e) {} }, theme);
  const page = await ctx.newPage();
  await page.goto(URL_BASE + path, { waitUntil: "load" });
  await page.waitForLoadState("networkidle", { timeout: 8000 }).catch(() => {});
  if (action === "search") { await page.keyboard.press("Control+k"); await page.waitForSelector("#search[open]"); await page.keyboard.type("saga"); await page.waitForTimeout(300); }
  if (action === "drawer") { await page.click("[data-drawer]"); await page.waitForTimeout(300); }
  if (action === "signin") { await page.click("[data-authorize]"); await page.waitForTimeout(200); }
  if (action === "wait") await page.waitForTimeout(2500);
  await page.waitForTimeout(250);
  await page.screenshot({ path: join(OUT, `${name}.png`), fullPage: full });
  await ctx.close();
}
await browser.close();
