import { describe, expect, it } from "vitest";
import type { JournalView, PostingView } from "./journal";
import type { Line } from "./model";
import { customerStatement, technicalStatement } from "./statementVersions";

const account = "0b0c3f2e-0a4f-4d3c-9d3e-8b7d6a5c4242";
const line = (revision: number, kind: string, amount: number, extra: Partial<Line> = {}): Line => ({
  id: `${account}:${revision}`,
  kind,
  eventType: kind === "account-opened" ? "AccountOpened" : "MoneyDeposited",
  amount,
  at: `2026-12-0${revision + 1}T10:00:00Z`,
  reference: null,
  revision,
  ...extra,
});
const own = (debit: number, credit: number): PostingView => ({ ledger: "2010", ledgerName: "Depósitos de clientes", accountId: account, debit, credit });
const cash = (debit: number, credit: number): PostingView => ({ ledger: "1010", ledgerName: "Caixa e liquidação", accountId: null, debit, credit });
const entry = (revision: number, postings: PostingView[]): JournalView => ({ id: `${account}:${revision}`, revision, eventType: "MoneyDeposited", kind: "deposit", counterpartyAccountId: null, correlationId: null, at: `2026-12-0${revision + 1}T10:00:00Z`, reference: null, postings });

const opened = line(0, "account-opened", 0);

describe("customerStatement", () => {
  it("lists only the lines that move money, oldest first, each with the balance after it", () => {
    const view = customerStatement([opened, line(1, "deposit", 100), line(2, "withdrawal", -30), line(3, "deposit", 5.5)], 3);
    expect(view.rows.map((r) => [r.line.amount, r.balance])).toEqual([[100, 100], [-30, 70], [5.5, 75.5]]);
    expect(view.inflow).toBe(105.5);
    expect(view.outflow).toBe(-30);
    expect(view.closing).toBe(75.5);
    expect(view.from).toBe(opened.at);
    expect(view.to).toBe("2026-12-04T10:00:00Z");
    expect(view.pending).toBe(0);
  });

  it("adds a long run of cents without float drift", () => {
    const lines = [opened, ...Array.from({ length: 9 }, (_, i) => line(i + 1, "deposit", 0.1))];
    const view = customerStatement(lines, 9);
    expect(view.closing).toBe(0.9);
    expect(view.rows[2]?.balance).toBe(0.3);
  });

  it("hands the customer version a line with nothing internal in it, not even in memory", () => {
    const other = "7d1e5a90-3c2b-4f6a-8e1d-2a9b4c6d9911";
    const correlation = "c0ffee00-1111-4222-8333-444455556666";
    const lines = [
      opened,
      line(1, "deposit", 100, { reference: "transfer:abc:credit", counterpartyAccountId: other, correlationId: correlation }),
      line(2, "card-purchase", -20, { eventType: "CardPurchaseAuthorized", reference: "card:xyz", merchant: "Corner Coffee", correlationId: correlation }),
    ];
    const view = customerStatement(lines, 2);
    expect(view.rows.map((r) => r.line)).toEqual([
      { key: 1, kind: "transfer-in", amount: 100, at: lines[1]!.at, counterparty: "•••• 9911" },
      { key: 2, kind: "card-purchase", amount: -20, at: lines[2]!.at, merchant: "Corner Coffee" },
    ]);
    const held = JSON.stringify(view);
    for (const internal of [account, other, correlation, "MoneyDeposited", "CardPurchaseAuthorized", "transfer:abc:credit", "card:xyz", "revision"]) {
      expect(held).not.toContain(internal);
    }
  });

  it("counts the events the stream has and the projection has not shown yet", () => {
    expect(customerStatement([opened, line(1, "deposit", 10)], 3).pending).toBe(2);
    expect(customerStatement([opened, line(1, "deposit", 10)], 1).pending).toBe(0);
    expect(customerStatement([opened, line(1, "deposit", 10), line(3, "deposit", 5)], 3).pending).toBe(0);
  });
});

describe("technicalStatement", () => {
  it("joins each line with the entry that shares its id and checks it against the line", () => {
    const view = technicalStatement([opened, line(1, "deposit", 100)], [entry(1, [cash(100, 0), own(0, 100)])], account, 1);
    expect(view.blocks.map((b) => [b.revision, b.state, b.check?.problem])).toEqual([[0, "no-postings", undefined], [1, "checked", undefined]]);
    expect(view.debit).toBe(100);
    expect(view.credit).toBe(100);
    expect(view.summary).toEqual({ total: 1, balanced: 1, first: undefined });
  });

  it("names the journal as behind when a line is above the journal's highest entry", () => {
    const lines = [opened, line(1, "deposit", 100), line(2, "deposit", 50)];
    const view = technicalStatement(lines, [entry(1, [cash(100, 0), own(0, 100)])], account, 2);
    expect(view.blocks.map((b) => [b.revision, b.state])).toEqual([[0, "no-postings"], [1, "checked"], [2, "journal-pending"]]);
    expect(view.journalPending).toBe(1);
    expect(view.gaps).toBe(0);
  });

  it("names the statement as behind when an entry is above the statement's highest line and checks it on its own postings", () => {
    const entries = [entry(1, [cash(100, 0), own(0, 100)]), entry(2, [cash(40, 0), own(0, 40)])];
    const view = technicalStatement([opened, line(1, "deposit", 100)], entries, account, 2);
    expect(view.blocks.map((b) => [b.revision, b.state])).toEqual([[0, "no-postings"], [1, "checked"], [2, "statement-pending"]]);
    expect(view.statementPending).toBe(1);
    expect(view.gaps).toBe(0);
    expect(view.blocks[2]?.check?.problem).toBeUndefined();
  });

  it("reports a hole in the middle of the journal as a gap, because the journal has already passed it", () => {
    const lines = [opened, line(1, "deposit", 100), line(2, "deposit", 50)];
    const view = technicalStatement(lines, [entry(2, [cash(50, 0), own(0, 50)])], account, 2);
    expect(view.blocks.map((b) => [b.revision, b.state])).toEqual([[0, "no-postings"], [1, "journal-gap"], [2, "checked"]]);
    expect(view.journalPending).toBe(0);
    expect(view.gaps).toBe(1);
  });

  it("reports a hole in the middle of the statement as a gap, because the statement has already passed it", () => {
    const entries = [entry(1, [cash(100, 0), own(0, 100)]), entry(2, [cash(40, 0), own(0, 40)]), entry(3, [cash(5, 0), own(0, 5)])];
    const view = technicalStatement([opened, line(1, "deposit", 100), line(3, "deposit", 5)], entries, account, 3);
    expect(view.blocks.map((b) => [b.revision, b.state])).toEqual([[0, "no-postings"], [1, "checked"], [2, "statement-gap"], [3, "checked"]]);
    expect(view.gaps).toBe(1);
    expect(view.statementPending).toBe(0);
  });

  it("treats an entry at the statement's highest line as a gap, not as an entry still on its way", () => {
    const lines = [opened, line(1, "deposit", 100, { id: "other-id" })];
    const view = technicalStatement(lines, [entry(1, [cash(100, 0), own(0, 100)])], account, 1);
    expect(view.blocks.filter((b) => b.revision === 1).map((b) => b.state).sort()).toEqual(["journal-gap", "statement-gap"]);
    expect(view.gaps).toBe(2);
  });

  it("names the rule an unbalanced entry breaks and counts it out of the total", () => {
    const view = technicalStatement([opened, line(1, "deposit", 100)], [entry(1, [cash(100, 0), own(0, 99.99)])], account, 1);
    expect(view.blocks[1]?.check?.problem).toBe("difference");
    expect(view.debit).toBe(100);
    expect(view.credit).toBe(99.99);
    expect(view.summary.balanced).toBe(0);
  });

  it("flags an entry whose postings on this account do not match the statement line", () => {
    const view = technicalStatement([opened, line(1, "deposit", 100)], [entry(1, [cash(90, 0), own(0, 90)])], account, 1);
    expect(view.blocks[1]?.check?.problem).toBe("line");
  });

  it("does not report a line written before lines carried a version as a gap, and never pairs it by position", () => {
    const legacy = (index: number, kind: string, amount: number): Line => ({ id: `${account}:legacy-${String(index).padStart(6, "0")}`, kind, eventType: "MoneyDeposited", amount, at: `2026-11-0${index + 1}T10:00:00Z`, reference: null, revision: null });
    const lines = [legacy(0, "account-opened", 0), legacy(1, "deposit", 100)];
    const view = technicalStatement(lines, [{ ...entry(1, [cash(100, 0), own(0, 100)]), id: `${account}:0000000001` }], account, 1);
    expect(view.blocks.map((b) => [b.revision, b.state, b.legacy, b.line ? "line" : "entry"])).toEqual([[0, "no-postings", true, "line"], [1, "unpaired", true, "line"], [1, "unpaired", false, "entry"]]);
    expect(view.gaps).toBe(0);
    expect(view.unpaired).toBe(1);
    expect(view.journalPending).toBe(0);
    expect(view.statementPending).toBe(0);
    expect(view.blocks[2]?.check?.problem).toBeUndefined();
  });

  it("still finds a real gap above the first line that carries a version in a history that starts with older lines", () => {
    const legacy = (index: number, amount: number): Line => ({ id: `${account}:legacy-${String(index).padStart(6, "0")}`, kind: index === 0 ? "account-opened" : "deposit", eventType: "MoneyDeposited", amount, at: `2026-11-0${index + 1}T10:00:00Z`, reference: null, revision: null });
    const lines = [legacy(0, 0), legacy(1, 100), line(2, "deposit", 50), line(4, "deposit", 5)];
    const entries = [{ ...entry(1, [cash(100, 0), own(0, 100)]), id: `${account}:0000000001` }, entry(2, [cash(50, 0), own(0, 50)]), entry(3, [cash(7, 0), own(0, 7)]), entry(4, [cash(5, 0), own(0, 5)])];
    const view = technicalStatement(lines, entries, account, 4);
    expect(view.blocks.filter((b) => !b.legacy).map((b) => [b.revision, b.state])).toEqual([[1, "unpaired"], [2, "checked"], [3, "statement-gap"], [4, "checked"]]);
    expect(view.gaps).toBe(1);
    expect(view.unpaired).toBe(1);
  });
});
