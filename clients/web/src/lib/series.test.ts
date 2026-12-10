import { describe, expect, it } from "vitest";
import { buildSeries, dayIndexOfPosition, positionAtEndOfDay, rangeTotals } from "./series";

const now = new Date(2026, 11, 10, 15, 0, 0);
const at = (day: number, hour = 12, minute = 0): string => new Date(2026, 11, day, hour, minute).toISOString();

describe("buildSeries", () => {
  it("returns a flat zero series for an empty account", () => {
    const s = buildSeries([], 7, now);
    expect(s).toHaveLength(8);
    expect(s.every((b) => b.closeCents === 0 && b.count === 0 && b.inCents === 0 && b.outCents === 0)).toBe(true);
    expect(s[7]!.last).toBeUndefined();
  });

  it("puts a single event on its day and carries it forward to today", () => {
    const s = buildSeries([{ kind: "deposit", amount: 150, at: at(8) }], 7, now);
    expect(s.map((b) => b.closeCents)).toEqual([0, 0, 0, 0, 0, 15000, 15000, 15000]);
    const day = s.find((b) => b.count === 1)!;
    expect(day.inCents).toBe(15000);
    expect(day.last).toEqual({ index: 0, kind: "deposit", cents: 15000, at: at(8), reference: null });
    expect(s[7]!.closeCents).toBe(15000);
  });

  it("sums several events on the same day and keeps the last one", () => {
    const lines = [
      { kind: "deposit", amount: 100, at: at(9, 9) },
      { kind: "withdrawal", amount: -30.5, at: at(9, 10) },
      { kind: "card-purchase", amount: -9.99, at: at(9, 18) },
    ];
    const s = buildSeries(lines, 7, now);
    const day = s.find((b) => b.count === 3)!;
    expect(day.inCents).toBe(10000);
    expect(day.outCents).toBe(3050 + 999);
    expect(day.closeCents).toBe(10000 - 3050 - 999);
    expect(day.last?.kind).toBe("card-purchase");
    expect(day.last?.index).toBe(2);
    expect(s[7]!.closeCents).toBe(5951);
  });

  it("carries the balance across days with no movement", () => {
    const s = buildSeries([{ kind: "deposit", amount: 10, at: at(4) }, { kind: "deposit", amount: 5, at: at(10, 9) }], 7, now);
    expect(s.map((b) => b.closeCents)).toEqual([0, 1000, 1000, 1000, 1000, 1000, 1000, 1500]);
  });

  it("goes negative cents correctly without float drift", () => {
    const lines = [
      { kind: "deposit", amount: 0.3, at: at(5) },
      { kind: "withdrawal", amount: -0.1, at: at(6) },
      { kind: "withdrawal", amount: -0.2, at: at(7) },
    ];
    const s = buildSeries(lines, 7, now);
    expect(s[7]!.closeCents).toBe(0);
    expect(Number.isInteger(s[7]!.closeCents)).toBe(true);
    expect(s.every((b) => Number.isInteger(b.closeCents))).toBe(true);
  });

  it("folds events older than the window into the opening balance", () => {
    const s = buildSeries([{ kind: "deposit", amount: 80, at: at(1) }, { kind: "withdrawal", amount: -20, at: at(9) }], 3, now);
    expect(s.map((b) => b.closeCents)).toEqual([8000, 8000, 6000, 6000]);
    expect(rangeTotals(s)).toEqual({ inCents: 0, outCents: 2000, changeCents: -2000 });
  });

  it("maps a day to the last event position and back", () => {
    const lines = [
      { kind: "account-opened", amount: 0, at: at(5) },
      { kind: "deposit", amount: 10, at: at(6) },
      { kind: "deposit", amount: 10, at: at(9) },
    ];
    const s = buildSeries(lines, 7, now);
    expect(positionAtEndOfDay(lines, s[3]!.endsAt)).toBe(1);
    expect(positionAtEndOfDay(lines, s[0]!.endsAt)).toBe(0);
    expect(dayIndexOfPosition(s, lines, 2)).toBe(6);
    expect(dayIndexOfPosition(s, lines, 99)).toBe(7);
  });
});
