import { describe, expect, it } from "vitest";
import { matchJournal, postingTotals, type JournalView } from "./journal";

const entry = (id: string, revision: number, kind: string): JournalView => ({ id, revision, kind, eventType: "MoneyDeposited", counterpartyAccountId: null, correlationId: null, at: "2026-12-01T10:01:00Z", reference: null, postings: [] });
const line = (id: string, kind: string, amount = 1) => ({ id, kind, eventType: "MoneyDeposited", amount, at: "2026-12-01T10:01:00Z", reference: null });

describe("matchJournal", () => {
  it("pairs each statement line with its journal entry by the stable id", () => {
    const lines = [line("a:0", "account-opened", 0), line("a:1", "deposit", 10), line("a:2", "transfer-out", -5)];
    const matched = matchJournal(lines, [entry("a:1", 1, "deposit"), entry("a:2", 2, "transfer-out")]);
    expect(matched.has(0)).toBe(false);
    expect(matched.get(1)?.revision).toBe(1);
    expect(matched.get(2)?.revision).toBe(2);
  });

  it("keeps two identical events apart because their ids differ", () => {
    const lines = [line("a:1", "deposit"), line("a:2", "deposit")];
    const matched = matchJournal(lines, [entry("a:2", 2, "deposit"), entry("a:1", 1, "deposit")]);
    expect([matched.get(0)?.revision, matched.get(1)?.revision]).toEqual([1, 2]);
  });

  it("never pairs by guessing: an entry with another id is left out", () => {
    expect(matchJournal([line("a:1", "deposit")], [entry("a:9", 9, "deposit")]).size).toBe(0);
  });
});

describe("postingTotals", () => {
  it("sums debits and credits in integer cents", () => {
    const totals = postingTotals([
      { ledger: "a", ledgerName: "A", accountId: null, debit: 0.1, credit: 0 },
      { ledger: "b", ledgerName: "B", accountId: null, debit: 0.2, credit: 0 },
      { ledger: "c", ledgerName: "C", accountId: null, debit: 0, credit: 0.3 },
    ]);
    expect(totals).toEqual({ debitCents: 30, creditCents: 30 });
  });
});
