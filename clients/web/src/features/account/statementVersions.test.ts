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

  it("counts the events the stream has and the projection has not shown yet", () => {
    expect(customerStatement([opened, line(1, "deposit", 10)], 3).pending).toBe(2);
    expect(customerStatement([opened, line(1, "deposit", 10)], 1).pending).toBe(0);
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

  it("names the side that is behind instead of reporting a mismatch", () => {
    const lines = [opened, line(1, "deposit", 100)];
    const entries = [entry(2, [cash(40, 0), own(0, 40)])];
    const view = technicalStatement(lines, entries, account, 2);
    expect(view.blocks.map((b) => [b.revision, b.state])).toEqual([[0, "no-postings"], [1, "journal-pending"], [2, "statement-pending"]]);
    expect(view.journalPending).toBe(1);
    expect(view.statementPending).toBe(1);
    expect(view.blocks[2]?.check?.problem).toBeUndefined();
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
});
