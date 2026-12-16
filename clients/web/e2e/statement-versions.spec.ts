import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page } from "@playwright/test";
import { CORRELATION, CURRENT, SAVINGS, account, balanceOf, currentMovements, savingsMovements, stubConsole, type StubOptions } from "./stubbed";

const desktop = { width: 1440, height: 900 };
const phone = { width: 390, height: 844 };
const sizes = [["desktop", desktop], ["phone", phone]] as const;

const current = account(CURRENT, currentMovements);
const savings = account(SAVINGS, savingsMovements);
const accounts = [current, savings];
const plain = (text: string | null) => (text ?? "").replace(/\s/g, " ");

async function open(page: Page, options: StubOptions) {
  await page.clock.setFixedTime(new Date("2026-12-09T12:00:00Z"));
  const stubbed = await stubConsole(page, options);
  let journalReads = 0;
  page.on("request", (request) => {
    if (request.url().endsWith("/journal")) journalReads++;
  });
  await page.goto(`/#/accounts/${CURRENT}`);
  await page.getByRole("tab", { name: "Extrato" }).click();
  return { stubbed, journalReads: () => journalReads };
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

const fitsTheWidth = (page: Page) => page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth);

for (const [device, viewport] of sizes) {
  test.describe(`the statement in two versions, ${device}`, () => {
    test("a customer reads the plain version, with nothing internal and no journal read", async ({ page }) => {
      await page.setViewportSize(viewport);
      const { stubbed, journalReads } = await open(page, { accounts });
      const statement = page.getByTestId("statement-customer");
      await expect(statement).toBeVisible();
      await expect(page.getByRole("group", { name: "Versão do extrato" })).toHaveCount(0);
      const rows = statement.getByRole("list", { name: "Movimentações do extrato" }).getByRole("listitem");
      await expect(rows).toHaveCount(currentMovements.length);
      await expect(rows.first()).toContainText("Depósito");
      await expect(rows.last()).toContainText("Corner Coffee");
      expect(plain(await page.getByTestId("statement-closing").textContent())).toBe("R$ 2.857,70");
      const text = (await statement.textContent()) ?? "";
      for (const internal of ["MoneyDeposited", "CardPurchaseAuthorized", "Salary", "seed:", CORRELATION.slice(0, 8), "Depósitos de clientes", "2010"]) expect(text).not.toContain(internal);
      expect(journalReads()).toBe(0);
      expect(await fitsTheWidth(page)).toBe(true);
      await accessible(page, `customer ${device}`);
      expect(stubbed.unexpected).toEqual([]);
    });

    test("the customer version says when the statement is behind the balance", async ({ page }) => {
      await page.setViewportSize(viewport);
      await page.clock.setFixedTime(new Date("2026-12-09T12:00:00Z"));
      const stubbed = await stubConsole(page, { accounts });
      await page.route(/\/api\/accounts\/accounts\/[0-9a-f-]{36}\/ledger$/, (route) =>
        route.fulfill({ json: { accountId: CURRENT, balance: balanceOf(current) + 10, version: current.lines.length, currency: "BRL", holderId: "3f6a1c2e-5b7d-4e8f-9a0b-1c2d3e4f5a6b" } }),
      );
      await page.goto(`/#/accounts/${CURRENT}`);
      await page.getByRole("tab", { name: "Extrato" }).click();
      await expect(page.getByTestId("statement-pending")).toHaveText("Mais 1 movimentação ainda está chegando a este extrato. O saldo no topo já conta com ela.");
      expect(plain(await page.getByTestId("statement-closing").textContent())).toBe("R$ 2.857,70");
      await accessible(page, `customer behind ${device}`);
      expect(stubbed.unexpected).toEqual([]);
    });

    test("with engineering details on, the technical version checks every journal and switches back", async ({ page }) => {
      await page.setViewportSize(viewport);
      const { stubbed, journalReads } = await open(page, { accounts, engineering: true });
      const statement = page.getByTestId("statement-technical");
      await expect(statement).toBeVisible();
      const blocks = statement.getByTestId("statement-block");
      await expect(blocks).toHaveCount(current.lines.length);
      await expect(blocks.first()).toHaveAttribute("data-state", "no-postings");
      await expect(blocks.nth(1)).toContainText("MoneyDeposited");
      await expect(blocks.nth(1).getByTestId("journal-stamp")).toHaveText("Fecha");
      await expect(statement.getByTestId("journal-tally")).toHaveText("7 de 7 lançamentos fecham");
      expect(plain(await page.getByTestId("statement-debits").textContent())).toBe(plain(await page.getByTestId("statement-credits").textContent()));
      expect(journalReads()).toBeGreaterThan(0);
      expect(await fitsTheWidth(page)).toBe(true);
      await accessible(page, `technical ${device}`);

      await page.getByRole("group", { name: "Versão do extrato" }).getByRole("button", { name: "Cliente" }).click();
      await expect(page.getByTestId("statement-customer")).toBeVisible();
      await expect(page.getByTestId("statement-technical")).toHaveCount(0);
      expect(stubbed.unexpected).toEqual([]);
    });

    test("an entry missing below the journal's highest entry is a failed check, not lag", async ({ page }) => {
      await page.setViewportSize(viewport);
      const holed = { ...current, entries: current.entries.filter((entry) => entry.revision !== 3) };
      const { stubbed } = await open(page, { accounts: [holed, savings], engineering: true });
      const statement = page.getByTestId("statement-technical");
      const hole = statement.locator('[data-testid="statement-block"][data-revision="3"]');
      await expect(hole).toHaveAttribute("data-state", "journal-gap");
      await expect(hole.getByTestId("statement-block-state")).toHaveText("Não confere");
      await expect(statement.getByTestId("statement-gaps")).toHaveText("1 versão do fluxo falta num lado que já passou dela. As projeções aplicam os eventos em ordem, então isso é uma lacuna, não atraso.");
      await expect(statement.getByTestId("journal-pending")).toHaveCount(0);
      expect(await fitsTheWidth(page)).toBe(true);
      await accessible(page, `technical gap ${device}`);
      expect(stubbed.unexpected).toEqual([]);
    });

    test("lines written before they carried a stream version are not paired and raise no failed check", async ({ page }) => {
      await page.setViewportSize(viewport);
      const legacy = { ...current, lines: current.lines.map((line, i) => ({ ...line, id: `${CURRENT}:legacy-${String(i).padStart(6, "0")}`, revision: null })) };
      const { stubbed } = await open(page, { accounts: [legacy, savings], engineering: true });
      const statement = page.getByTestId("statement-technical");
      await expect(statement.locator('[data-testid="statement-block"][data-state="unpaired"]')).toHaveCount(2 * currentMovements.length);
      await expect(statement.getByTestId("statement-gaps")).toHaveCount(0);
      await expect(statement.getByText("Não confere")).toHaveCount(0);
      await expect(statement.getByTestId("statement-unpaired")).toContainText(`${currentMovements.length} linhas que movem dinheiro foram gravadas antes`);
      await expect(statement.getByTestId("journal-tally")).toHaveText(`${currentMovements.length} de ${currentMovements.length} lançamentos fecham`);
      expect(await fitsTheWidth(page)).toBe(true);
      await accessible(page, `technical legacy ${device}`);
      expect(stubbed.unexpected).toEqual([]);
    });
  });
}
