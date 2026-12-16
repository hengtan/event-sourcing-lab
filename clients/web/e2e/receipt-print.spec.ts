import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page } from "@playwright/test";
import { CURRENT, SAVINGS, TRANSFER, account, currentMovements, savingsMovements, stubConsole, transfer, type StubOptions } from "./stubbed";

const desktop = { width: 1440, height: 900 };
const phone = { width: 390, height: 844 };
const sizes = [["desktop", desktop], ["phone", phone]] as const;
const accounts = [account(CURRENT, currentMovements), account(SAVINGS, savingsMovements)];
const A4_HEIGHT_PX = (297 / 25.4) * 96;

async function open(page: Page, options: StubOptions) {
  await page.clock.setFixedTime(new Date("2026-12-09T12:00:00Z"));
  await page.addInitScript(() => {
    const seen = window as unknown as { printed: number; sheetWhilePrinting: string };
    seen.sheetWhilePrinting = "none";
    addEventListener("afterprint", () => {
      seen.sheetWhilePrinting = document.querySelector(".sheet") ? "present" : "missing";
    });
    (window as unknown as { printed: number }).printed = 0;
    window.print = () => void ((window as unknown as { printed: number }).printed += 1);
  });
  const stubbed = await stubConsole(page, options);
  await page.goto(`/#/transfers/${TRANSFER}`);
  return stubbed;
}

async function accessible(page: Page, label: string) {
  for (const scheme of ["light", "dark"] as const) {
    await page.emulateMedia({ colorScheme: scheme });
    await page.waitForTimeout(300);
    const result = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze();
    expect(result.violations.map((v) => `${label}, ${scheme}: ${v.id} at ${v.nodes.map((n) => n.target.join(" ")).join(" | ")}`)).toEqual([]);
  }
  await page.emulateMedia({ colorScheme: "light" });
}

/** Counts the page objects of a PDF that Chrome wrote, which keeps each page dictionary readable in the file. */
const pagesIn = (pdf: Buffer): number => (pdf.toString("latin1").match(/\/Type\s*\/Page(?!s)/g) ?? []).length;

/** The page sizes of a PDF in points, rounded, read from each page's MediaBox. */
const sizesIn = (pdf: Buffer): string[] =>
  [...pdf.toString("latin1").matchAll(/\/MediaBox\s*\[\s*0\s+0\s+([\d.]+)\s+([\d.]+)\s*\]/g)].map((m) => `${Math.round(Number(m[1]))}x${Math.round(Number(m[2]))}`);

const A4_POINTS = "595x842";

/** What the browser does when the reader prints from its own menu: announce it, then lay the page out for print. */
async function printFromTheMenu(page: Page) {
  await page.evaluate(() => window.dispatchEvent(new Event("beforeprint")));
  await page.emulateMedia({ media: "print", colorScheme: "dark" });
}

const fitsTheWidth = (page: Page) => page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth);

test.describe("the receipt you keep", () => {
  for (const [device, viewport] of sizes) {
    test(`copies as plain text and offers print, ${device}`, async ({ page, context }) => {
      await context.grantPermissions(["clipboard-read", "clipboard-write"]);
      await page.setViewportSize(viewport);
      const stubbed = await open(page, { accounts, transfers: [transfer("Completed")] });
      await expect(page.getByRole("heading", { name: "Transferência concluída" })).toBeVisible();
      await expect(page.getByRole("img", { name: "Código de barras do comprovante TRF-8kQ2xzAb" })).toBeVisible();
      await expect(page.getByTestId("receipt-sheet")).toHaveCount(0);

      await page.getByRole("button", { name: "Copiar como texto" }).click();
      await expect(page.getByText("Comprovante copiado como texto")).toBeVisible();
      const text = await page.evaluate(() => navigator.clipboard.readText());
      const lines = text.split("\n");
      expect(lines[1]!.trim()).toBe("COMPROVANTE DE TRANSFERÊNCIA");
      expect(text).toMatch(/^De {2,}•••• 4242$/m);
      expect(text).toMatch(/^Para {2,}•••• 9911$/m);
      expect(text).toMatch(/^Código do comprovante {2,}TRF-8kQ2xzAb$/m);
      expect(text).toContain(TRANSFER);
      expect(text).not.toContain(CURRENT);
      expect(text).not.toContain(SAVINGS);
      for (const line of lines) expect(line.length).toBeLessThanOrEqual(46);

      await page.getByRole("button", { name: "Imprimir ou salvar em PDF" }).click();
      expect(await page.evaluate(() => (window as unknown as { printed: number }).printed)).toBe(1);
      await expect(page.getByTestId("receipt-sheet")).toBeAttached();
      await expect(page.getByTestId("receipt-sheet")).toBeHidden();
      expect(await fitsTheWidth(page)).toBe(true);
      await accessible(page, `receipt ${device}`);
      expect(stubbed.unexpected).toEqual([]);
    });
  }

  for (const status of ["Completed", "Compensated"] as const) {
    test(`prints the ${status.toLowerCase()} receipt alone, on one A4 page`, async ({ page }) => {
      await page.setViewportSize(desktop);
      const stubbed = await open(page, { accounts, transfers: [transfer(status)] });
      await expect(page.getByRole("button", { name: "Imprimir ou salvar em PDF" })).toBeVisible();

      await printFromTheMenu(page);
      const sheet = page.getByTestId("receipt-sheet");
      await expect(sheet).toBeVisible();
      await expect(sheet).toContainText(status === "Completed" ? "Transferência concluída" : "Transferência desfeita");
      for (const chrome of [".side", ".topbar", ".col-main", ".col-aside", "h1"]) await expect(page.locator(chrome).first()).toBeHidden();
      const height = await sheet.evaluate((el) => el.getBoundingClientRect().height);
      expect(height).toBeLessThan(A4_HEIGHT_PX);
      expect(await sheet.evaluate((el) => getComputedStyle(el).backgroundColor)).toBe("rgb(255, 255, 255)");

      const pdf = await page.pdf({ printBackground: true, preferCSSPageSize: true });
      expect(pagesIn(pdf)).toBe(1);
      expect(sizesIn(pdf)).toEqual([A4_POINTS]);
      expect(stubbed.unexpected).toEqual([]);
    });
  }

  test("the browser's own print to PDF lays out the sheet, and takes it away afterwards", async ({ page }) => {
    await page.setViewportSize(desktop);
    await open(page, { accounts, transfers: [transfer("Completed")] });
    await expect(page.getByRole("button", { name: "Imprimir ou salvar em PDF" })).toBeVisible();
    await expect(page.getByTestId("receipt-sheet")).toHaveCount(0);
    const pdf = await page.pdf({ printBackground: true, preferCSSPageSize: true });
    expect(await page.evaluate(() => (window as unknown as { sheetWhilePrinting: string }).sheetWhilePrinting)).toBe("present");
    expect(pagesIn(pdf)).toBe(1);
    expect(sizesIn(pdf)).toEqual([A4_POINTS]);
    await expect(page.getByTestId("receipt-sheet")).toHaveCount(0);
  });

  test("an open saga log stays off the printed page", async ({ page }) => {
    await page.setViewportSize(desktop);
    await open(page, { accounts, engineering: true, transfers: [transfer("Completed")] });
    await page.getByTestId("saga-log-open").click();
    const log = page.getByRole("dialog", { name: "Registro da saga" });
    await expect(log).toBeVisible();
    await printFromTheMenu(page);
    await expect(log).toBeHidden();
    await expect(page.getByTestId("receipt-sheet")).toBeVisible();
    const pdf = await page.pdf({ printBackground: true, preferCSSPageSize: true });
    expect(pagesIn(pdf)).toBe(1);
    expect(sizesIn(pdf)).toEqual([A4_POINTS]);
  });

  test("offers nothing to print while the transfer still runs", async ({ page }) => {
    await page.setViewportSize(desktop);
    await open(page, { accounts, transfers: [transfer("Completed", { status: "Running", history: ["debit-source:done"], steps: [], receiptCode: null })] });
    await expect(page.getByRole("heading", { name: "Em andamento" })).toBeVisible();
    await expect(page.getByRole("button", { name: "Imprimir ou salvar em PDF" })).toHaveCount(0);
    await printFromTheMenu(page);
    await expect(page.getByTestId("receipt-sheet")).toHaveCount(0);
  });
});
