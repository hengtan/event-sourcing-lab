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
