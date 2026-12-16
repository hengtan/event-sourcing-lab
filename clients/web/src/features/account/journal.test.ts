import { act, renderHook, waitFor } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import type { AccountsApi } from "../../lib/lab";
import { checkJournal, matchJournal, postingTotals, summarizeJournals, useJournal, type JournalView, type PostingView } from "./journal";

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

const account = "0b0c3f2e-0a4f-4d3c-9d3e-8b7d6a5c4242";
const debit = (value: number, accountId: string | null = null): PostingView => ({ ledger: "d", ledgerName: "D", accountId, debit: value, credit: 0 });
const credit = (value: number, accountId: string | null = null): PostingView => ({ ledger: "c", ledgerName: "C", accountId, debit: 0, credit: value });

describe("checkJournal", () => {
  it("passes an entry whose debits equal its credits and names no problem", () => {
    expect(checkJournal({ postings: [debit(64.9, account), credit(64.9)] })).toEqual({ debit: 64.9, credit: 64.9, difference: 0 });
  });

  it("names an entry with fewer than two postings before anything else", () => {
    expect(checkJournal({ postings: [] }).problem).toBe("postings");
    expect(checkJournal({ postings: [debit(10)] }).problem).toBe("postings");
  });

  it.each([
    ["a posting with no amount", { ledger: "x", ledgerName: "X", accountId: null, debit: 0, credit: 0 }],
    ["a posting with both sides filled", { ledger: "x", ledgerName: "X", accountId: null, debit: 10, credit: 10 }],
    ["a posting with a negative side", { ledger: "x", ledgerName: "X", accountId: null, debit: -10, credit: 0 }],
    ["a posting that is not a number", { ledger: "x", ledgerName: "X", accountId: null, debit: Number.NaN, credit: 0 }],
  ])("names %s as an amount problem, even when the sums would still close", (_, bad) => {
    expect(checkJournal({ postings: [debit(10), credit(10), bad] }).problem).toBe("amount");
  });

  it("names the difference and says how much it is", () => {
    const check = checkJournal({ postings: [debit(64.9, account), credit(64.89)] });
    expect(check.problem).toBe("difference");
    expect(check.difference).toBe(0.01);
  });

  it("does not let binary fractions raise a false alarm", () => {
    expect(checkJournal({ postings: [debit(0.1), debit(0.2), credit(0.3)] }).problem).toBeUndefined();
    expect(checkJournal({ postings: [debit(1234567.89), debit(0.11), credit(1234568)] }).problem).toBeUndefined();
  });

  it("closes a three-decimal currency that would not close in cents", () => {
    const postings = [debit(0.005), debit(0.005), credit(0.01)];
    const cents = postingTotals(postings);
    expect(cents.debitCents).not.toBe(cents.creditCents);
    expect(checkJournal({ postings })).toEqual({ debit: 0.01, credit: 0.01, difference: 0 });
  });

  it("closes a currency with no decimals and one with four", () => {
    expect(checkJournal({ postings: [debit(1500), credit(1000), credit(500)] }).problem).toBeUndefined();
    expect(checkJournal({ postings: [debit(0.0001), debit(0.0002), credit(0.0003)] }).problem).toBeUndefined();
  });

  it("still counts a remainder below one cent as a difference", () => {
    const postings = [debit(10.004), credit(10)];
    const cents = postingTotals(postings);
    expect(cents.debitCents).toBe(cents.creditCents);
    const check = checkJournal({ postings });
    expect(check.problem).toBe("difference");
    expect(check.difference).toBe(0.004);
  });

  it("compares the movement on the account with the statement line, money in and money out", () => {
    expect(checkJournal({ postings: [debit(64.9, account), credit(64.9)] }, { accountId: account, amount: -64.9 }).problem).toBeUndefined();
    expect(checkJournal({ postings: [debit(1800), credit(1800, account)] }, { accountId: account, amount: 1800 }).problem).toBeUndefined();
    expect(checkJournal({ postings: [debit(64.9, account), credit(64.9)] }, { accountId: account, amount: -60 }).problem).toBe("line");
    expect(checkJournal({ postings: [debit(64.9, account), credit(64.9)] }, { accountId: account, amount: 64.9 }).problem).toBe("line");
  });

  it("skips the comparison with the line when no posting names the account", () => {
    expect(checkJournal({ postings: [debit(64.9), credit(64.9)] }, { accountId: account, amount: -1 }).problem).toBeUndefined();
  });

  it("reports the earlier rule first when more than one fails", () => {
    expect(checkJournal({ postings: [debit(10, account), credit(9)] }, { accountId: account, amount: -1 }).problem).toBe("difference");
  });
});

describe("summarizeJournals", () => {
  const journal = (revision: number, postings: PostingView[]): JournalView => ({ ...entry(`a:${revision}`, revision, "deposit"), postings });

  it("counts the entries that close and points at the first one that does not", () => {
    const lines = [line("a:1", "deposit", 10), line("a:2", "card-purchase", -5), line("a:3", "card-purchase", -7)];
    const summary = summarizeJournals(lines, [journal(3, [debit(7, account), credit(6)]), journal(1, [debit(10), credit(10, account)]), journal(2, [debit(5, account), credit(4.5)])], account);
    expect(summary).toEqual({ total: 3, balanced: 1, first: { revision: 2, problem: "difference", difference: 0.5 } });
  });

  it("has nothing to point at when every entry closes", () => {
    const lines = [line("a:1", "deposit", 10)];
    expect(summarizeJournals(lines, [journal(1, [debit(10), credit(10, account)])], account)).toEqual({ total: 1, balanced: 1, first: undefined });
  });

  it("never reports an entry the statement has not caught up with as a mismatch", () => {
    expect(summarizeJournals([], [journal(1, [debit(10), credit(10, account)])], account).balanced).toBe(1);
    expect(summarizeJournals([line("a:1", "deposit", 99)], [journal(1, [debit(10), credit(10, account)])], account).first?.problem).toBe("line");
  });
});

describe("useJournal", () => {
  it("says a second read is busy until the journal answers it", async () => {
    const answers: Array<(value: unknown) => void> = [];
    const GET = vi.fn(() => new Promise((resolve) => answers.push(resolve)));
    const api = { accounts: { GET } } as unknown as Pick<AccountsApi, "accounts">;
    const { result } = renderHook(() => useJournal(api, "a", true, 1));
    await waitFor(() => expect(GET).toHaveBeenCalledTimes(1));
    expect(result.current.reloading).toBe(false);
    await act(async () => answers[0]!({ error: { status: 503 } }));
    expect(result.current.failed).toBe(true);
    act(() => result.current.reload());
    await waitFor(() => expect(GET).toHaveBeenCalledTimes(2));
    expect(result.current.reloading).toBe(true);
    await act(async () => answers[1]!({ data: { entries: [] } }));
    expect(result.current.reloading).toBe(false);
    expect(result.current.failed).toBe(false);
    expect(result.current.entries).toEqual([]);
  });
});
