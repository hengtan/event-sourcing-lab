import { test, expect } from "@playwright/test";

test.use({ permissions: ["clipboard-read", "clipboard-write"] });

test("Copy page puts the page's Markdown on the clipboard and says so", async ({ page }) => {
  await page.goto("/docs/en/decisions/");
  const copy = page.locator(".page-copy");
  await expect(copy).toHaveText("Copy page");
  await copy.click();
  await expect(copy).toHaveText("Copied");
  await expect(page.locator("[data-copy-status]")).toHaveText("Copied");
  const md = await page.evaluate(() => navigator.clipboard.readText());
  expect(md.startsWith("# Decisions\n\n")).toBe(true);
  expect(md).toContain("Ruled out: ");
  expect(md).toContain("Superseded by [Images are built once and promoted by digest](/docs/en/decisions/#build-once).");
  await expect(copy).toHaveText("Copy page", { timeout: 5_000 });
});

const recordClipboardCalls = () => {
  window.__clipboardCalls = [];
  let inClick = false;
  addEventListener("click", () => { inClick = true; }, true);
  addEventListener("click", () => { inClick = false; });
  for (const name of ["write", "writeText"]) {
    const real = navigator.clipboard[name].bind(navigator.clipboard);
    navigator.clipboard[name] = (...args) => { window.__clipboardCalls.push({ name, inClick }); return real(...args); };
  }
};

test("Copy page asks for the clipboard inside the click, before the Markdown arrives, as WebKit requires", async ({ page }) => {
  await page.addInitScript(recordClipboardCalls);
  let release;
  const held = new Promise((r) => { release = r; });
  await page.route("**/decisions/index.md", async (route) => { await held; await route.continue(); });
  await page.goto("/docs/en/decisions/");
  await page.locator(".page-copy").click();
  expect(await page.evaluate(() => window.__clipboardCalls)).toEqual([{ name: "write", inClick: true }]);
  release();
  await expect(page.locator(".page-copy")).toHaveText("Copied");
  expect((await page.evaluate(() => navigator.clipboard.readText())).startsWith("# Decisions\n\n")).toBe(true);
});

test("without ClipboardItem, Copy page falls back to writing the text once it arrives", async ({ page }) => {
  await page.addInitScript(() => { delete window.ClipboardItem; });
  await page.addInitScript(recordClipboardCalls);
  await page.goto("/docs/pt/decisions/");
  await page.locator(".page-copy").click();
  await expect(page.locator(".page-copy")).toHaveText("Copiado");
  expect(await page.evaluate(() => window.__clipboardCalls.map((c) => c.name))).toEqual(["writeText"]);
  expect((await page.evaluate(() => navigator.clipboard.readText())).startsWith("# Decisões\n\n")).toBe(true);
});

test("when the copy cannot be made, Copy page says so instead of staying silent", async ({ page }) => {
  await page.route("**/decisions/index.md", (route) => route.fulfill({ status: 503, body: "" }));
  await page.goto("/docs/en/decisions/");
  const copy = page.locator(".page-copy");
  await copy.click();
  await expect(copy).toHaveText("Copy failed");
  await expect(copy).toHaveClass(/is-failed/);
  await expect(page.locator("[data-copy-status]")).toHaveText("Copy failed");
  await expect(copy).toHaveText("Copy page", { timeout: 8_000 });
  await expect(page.locator("[data-copy-status]")).toHaveText("");
});

test("the page menu opens the Markdown copy and the llms.txt index", async ({ page, request }) => {
  await page.goto("/docs/pt/architecture/ledger/guide/");
  await page.locator(".page-more summary").click();
  const view = page.getByRole("link", { name: "Ver em Markdown" });
  await expect(view).toBeVisible();
  await expect(page.getByRole("link", { name: "Índice de todas as páginas (llms.txt)" })).toHaveAttribute("href", "/docs/llms.txt");
  const mdUrl = await view.getAttribute("href");
  expect(mdUrl).toBe("/docs/pt/architecture/ledger/guide/index.md");
  await page.keyboard.press("Escape");
  await expect(view).toBeHidden();
  await expect(page.locator(".page-more summary")).toBeFocused();
  const res = await request.get(mdUrl);
  expect(res.status()).toBe(200);
  expect(res.headers()["content-type"]).toContain("text/markdown");
  expect(await res.text()).toMatch(/^# Razão: /);
  const llms = await request.get("/docs/llms.txt");
  expect(llms.headers()["content-type"]).toContain("text/plain");
  expect(await llms.text()).toContain("(/docs/pt/architecture/ledger/guide/index.md)");
});

test("a superseded decision is marked and leads to the one that replaced it", async ({ page }) => {
  await page.goto("/docs/pt/decisions/#build-on-server");
  const old = page.locator("#build-on-server");
  await expect(old.locator(".adr-chip")).toHaveText("Substituída");
  await old.getByRole("link", { name: "As imagens são construídas uma vez e promovidas pelo digest" }).click();
  await expect(page).toHaveURL(/#build-once$/);
  await expect(page.locator("#build-once .adr-status")).toContainText("Substitui O servidor constrói as imagens que roda");
  await expect(page.locator("#build-once .adr-alt .adr-k")).toHaveText("Descartado");
});
