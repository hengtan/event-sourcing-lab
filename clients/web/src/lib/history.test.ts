import { describe, expect, it } from "vitest";
import { buildHistory, movementAtPosition } from "./history";

const now = new Date(2026, 11, 10, 15, 0, 0);
const at = (day: number, hour = 12, month = 11): string => new Date(2026, month, day, hour, 0).toISOString();

describe("buildHistory", () => {
  it("has no movements and a zero summary for an account that only opened", () => {
    const h = buildHistory([{ kind: "account-opened", amount: 0, at: at(8) }], 30, now);
    expect(h.movements).toEqual([]);
    expect(h.summary).toMatchObject({ startCents: 0, endCents: 0, netCents: 0, count: 0, averageCents: 0, largestInCents: 0, largestOutCents: 0 });
  });

  it("starts the window at the first event with a lead-in when the history is shorter than the range", () => {
    const first = Date.parse(at(8, 9));
    const h = buildHistory([{ kind: "account-opened", amount: 0, at: at(8, 9) }, { kind: "deposit", amount: 100, at: at(8, 10) }], 30, now);
    expect(h.start).toBeLessThan(first);
    expect(first - h.start).toBeLessThanOrEqual(24 * 3_600_000);
    expect(h.historyStart).toBe(first);
    expect(h.end).toBe(now.getTime());
  });

  it("keeps the full range and no history note when the history is longer", () => {
    const h = buildHistory([{ kind: "deposit", amount: 80, at: at(1) }, { kind: "withdrawal", amount: -20, at: at(9) }], 3, now);
    expect(h.start).toBe(new Date(2026, 11, 7).getTime());
    expect(h.historyStart).toBeUndefined();
    expect(h.openingCents).toBe(8000);
    expect(h.movements.map((m) => m.balanceCents)).toEqual([6000]);
    expect(h.summary).toMatchObject({ startCents: 8000, endCents: 6000, netCents: -2000, outCents: 2000, inCents: 0 });
  });

  it("computes the balance after each movement without float drift", () => {
    const h = buildHistory(
      [
        { kind: "deposit", amount: 0.3, at: at(5) },
        { kind: "withdrawal", amount: -0.1, at: at(6) },
        { kind: "withdrawal", amount: -0.2, at: at(7) },
      ],
      30,
      now,
    );
    expect(h.movements.map((m) => m.balanceCents)).toEqual([30, 20, 0]);
    expect(h.summary.endCents).toBe(0);
  });

  it("summarises largest in, largest out, count and average from real movements", () => {
    const h = buildHistory(
      [
        { kind: "deposit", amount: 100, at: at(5) },
        { kind: "withdrawal", amount: -30.5, at: at(6) },
        { kind: "card-purchase", amount: -9.99, at: at(7) },
        { kind: "deposit", amount: 250, at: at(8) },
      ],
      30,
      now,
    );
    const s = h.summary;
    expect(s.inCents).toBe(35000);
    expect(s.outCents).toBe(4049);
    expect(s.largestInCents).toBe(25000);
    expect(s.largestInAt).toBe(Date.parse(at(8)));
    expect(s.largestOutCents).toBe(3050);
    expect(s.largestOutAt).toBe(Date.parse(at(6)));
    expect(s.count).toBe(4);
    expect(s.averageCents).toBe(Math.round(39049 / 4));
    expect(s.netCents).toBe(30951);
  });

  it("groups flows by day and sums them to the summary", () => {
    const h = buildHistory([{ kind: "deposit", amount: 10, at: at(9, 9) }, { kind: "withdrawal", amount: -4, at: at(9, 18) }, { kind: "deposit", amount: 5, at: at(10, 9) }], 7, now);
    const nine = h.flows.find((f) => f.day === new Date(2026, 11, 9).getTime())!;
    expect(nine).toMatchObject({ inCents: 1000, outCents: 400, count: 2 });
    expect(h.flows.reduce((n, f) => n + f.inCents, 0)).toBe(h.summary.inCents);
    expect(h.flows.reduce((n, f) => n + f.outCents, 0)).toBe(h.summary.outCents);
    expect(h.flows.every((f) => f.from >= h.start && f.to <= h.end)).toBe(true);
  });

  it("supports a negative running balance and huge amounts", () => {
    const h = buildHistory([{ kind: "deposit", amount: 10, at: at(8) }, { kind: "withdrawal", amount: -25, at: at(9) }, { kind: "deposit", amount: 1234567890.12, at: at(10, 9) }], 30, now);
    expect(h.movements.map((m) => m.balanceCents)).toEqual([1000, -1500, 123456789012 - 1500]);
    expect(h.summary.largestInCents).toBe(123456789012);
  });

  it("ignores lines with an invalid date and keeps the order of same-time lines", () => {
    const h = buildHistory([{ kind: "deposit", amount: 5, at: "nope" }, { kind: "deposit", amount: 1, at: at(9) }, { kind: "deposit", amount: 2, at: at(9) }], 30, now);
    expect(h.movements.map((m) => m.index)).toEqual([1, 2]);
  });
});

describe("movementAtPosition", () => {
  it("finds the last movement at or before a line position", () => {
    const h = buildHistory([{ kind: "account-opened", amount: 0, at: at(5) }, { kind: "deposit", amount: 10, at: at(6) }, { kind: "deposit", amount: 10, at: at(9) }], 30, now);
    expect(movementAtPosition(h, 0)).toBe(-1);
    expect(movementAtPosition(h, 1)).toBe(0);
    expect(movementAtPosition(h, 99)).toBe(1);
  });
});
