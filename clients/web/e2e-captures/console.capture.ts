import { mkdirSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { expect, test, type Page } from "@playwright/test";
import { CURRENT, SAVINGS, TRANSFER, account, currentMovements, savingsMovements, stubConsole, transfer, type StubAccount, type StubOptions } from "../e2e/stubbed";

/**
 * Writes the console captures the docs home shows under "See it running", in both languages and both themes.
 * Every call is answered by the same fixed demo data the browser tests use, and the clock is pinned, so two runs on
 * the same commit draw the same screens, apart from a few anti-aliased pixels, which is why the pictures are never
 * compared pixel by pixel. Run it with `make screenshots`, which then records the fingerprints that
 * `docs-public/tests/captures.test.mjs` compares on every pull request.
 */

const OUT = join(dirname(fileURLToPath(import.meta.url)), "../../../docs/imagens/console");
const VIEWPORT = { width: 1280, height: 800 };

interface Capture {
  id: string;
  route: string;
  ready: (page: Page) => Promise<void>;
  options: (accounts: StubAccount[]) => StubOptions;
}

const captures: readonly Capture[] = [
  {
    id: "account",
    route: `#/accounts/${CURRENT}`,
    options: (accounts) => ({ accounts }),
    ready: async (page) => {
      await expect(page.getByText("Corner Coffee").first()).toBeVisible();
    },
  },
  {
    id: "transfer-completed",
    route: `#/transfers/${TRANSFER}`,
    options: (accounts) => ({ accounts, transfers: [transfer("Completed")] }),
    ready: async (page) => {
      await expect(page.locator(".receipt-mark[data-status='Completed']").first()).toBeVisible();
    },
  },
  {
    id: "transfer-compensated",
    route: `#/transfers/${TRANSFER}`,
    options: (accounts) => ({ accounts, transfers: [transfer("Compensated")] }),
    ready: async (page) => {
      await expect(page.locator(".receipt-mark[data-status='Compensated']").first()).toBeVisible();
    },
  },
];

const languages = [
  { dir: "en", locale: "en", tenant: "uk", currency: "GBP" },
  { dir: "pt", locale: "pt-BR", tenant: "br", currency: "BRL" },
] as const;

const STILL = "*,*::before,*::after{transition:none!important;animation:none!important;caret-color:transparent!important}[data-sonner-toaster]{display:none!important}";

for (const { dir, locale, tenant, currency } of languages) {
  const accounts = [account(CURRENT, currentMovements, currency), account(SAVINGS, savingsMovements, currency)];
  for (const theme of ["light", "dark"] as const) {
    for (const capture of captures) {
      test(`${capture.id}, ${dir}, ${theme}`, async ({ browser }) => {
        const context = await browser.newContext({ viewport: VIEWPORT, deviceScaleFactor: 2, colorScheme: theme, reducedMotion: "reduce" });
        const page = await context.newPage();
        await page.clock.setFixedTime(new Date("2026-12-09T12:00:00Z"));
        await page.addInitScript((value) => localStorage.setItem("lab.theme", value), theme);
        const stubbed = await stubConsole(page, { ...capture.options(accounts), locale, tenant, email: "ana@example.com" });
        await page.goto(`/${capture.route}`);
        await capture.ready(page);
        await page.waitForLoadState("networkidle");
        await page.addStyleTag({ content: STILL });
        await page.evaluate(() => document.fonts.ready);
        await expect(page.locator("html")).toHaveAttribute("data-theme", theme);
        const path = join(OUT, dir, `${capture.id}-${theme}.png`);
        mkdirSync(dirname(path), { recursive: true });
        await page.screenshot({ path, animations: "disabled" });
        expect(stubbed.unexpected.filter((call) => !/\/stream$/.test(call))).toEqual([]);
        await context.close();
      });
    }
  }
}
