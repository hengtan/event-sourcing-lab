import { describe, expect, it } from "vitest";
import { matchJournal, postingTotals, type JournalView } from "./journal";

const entry = (revision: number, kind: string, at: string, reference: string | null): JournalView => ({ revision, kind, at, reference, postings: [] });

describe("matchJournal", () => {
  it("pairs each statement line with its journal entry by kind, instant and reference", () => {
    const lines = [
      { kind: "account-opened", amount: 0, at: "2026-12-01T10:00:00Z", reference: null },
      { kind: "deposit", amount: 10, at: "2026-12-01T10:01:00Z", reference: null },
      { kind: "transfer-out", amount: -5, at: "2026-12-01T10:02:00Z", reference: "t1:debit" },
    ];
    const entries = [entry(1, "deposit", "2026-12-01T10:01:00.000+00:00", null), entry(2, "transfer-out", "2026-12-01T10:02:00Z", "t1:debit")];
    const matched = matchJournal(lines, entries);
    expect(matched.has(0)).toBe(false);
    expect(matched.get(1)?.revision).toBe(1);
    expect(matched.get(2)?.revision).toBe(2);
  });

  it("keeps two identical events apart by consuming entries in order", () => {
    const at = "2026-12-01T10:01:00Z";
    const lines = [{ kind: "deposit", amount: 1, at, reference: null }, { kind: "deposit", amount: 1, at, reference: null }];
    const matched = matchJournal(lines, [entry(1, "deposit", at, null), entry(2, "deposit", at, null)]);
    expect([matched.get(0)?.revision, matched.get(1)?.revision]).toEqual([1, 2]);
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
