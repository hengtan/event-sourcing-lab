import { describe, expect, it } from "vitest";
import { buildHistory, clusterMovements } from "./history";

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

describe("clusterMovements", () => {
  const at2 = (second: number): string => new Date(2026, 11, 10, 11, 0, second).toISOString();
  const hist = buildHistory(
    [
      { kind: "deposit", amount: 100, at: at2(1) },
      { kind: "deposit", amount: 50, at: at2(2) },
      { kind: "withdrawal", amount: -30, at: at2(3) },
      { kind: "deposit", amount: 10, at: new Date(2026, 11, 10, 14, 0).toISOString() },
    ],
    7,
    now,
  );
  const xOf = (time: number): number => ((time - hist.start) / (hist.end - hist.start)) * 600;

  it("folds movements that land within the same few pixels into one net step", () => {
    const clusters = clusterMovements(hist.movements, hist.openingCents, xOf, 16);
    expect(clusters).toHaveLength(2);
    expect(clusters[0]).toMatchObject({ inCents: 15000, outCents: 3000, balanceCents: 12000, openingCents: 0 });
    expect(clusters[0]!.movements).toHaveLength(3);
    expect(clusters[1]).toMatchObject({ openingCents: 12000, balanceCents: 13000 });
  });

  it("keeps every movement apart when the gap is zero and no two clusters share an x within the gap", () => {
    const clusters = clusterMovements(hist.movements, hist.openingCents, xOf, 16);
    for (let i = 1; i < clusters.length; i++) expect(clusters[i]!.x - clusters[i - 1]!.x).toBeGreaterThan(16);
    expect(clusterMovements(hist.movements, 0, xOf, -1)).toHaveLength(4);
  });

  it("places a cluster at the x of its last movement, the same x for the same timestamp", () => {
    const clusters = clusterMovements(hist.movements, 0, xOf, 16);
    expect(clusters[0]!.x).toBe(xOf(hist.movements[2]!.time));
    expect(clusters[0]!.time).toBe(hist.movements[2]!.time);
  });

  it("never leaves two clusters closer than the gap, even when a late member of one sits next to the start of the next", () => {
    const base = Date.UTC(2026, 11, 10);
    const raw = [0, 14, 15.5, 60, 61, 75.5].map((px, i) => ({ index: i, kind: "deposit", cents: 100, balanceCents: 100 * (i + 1), time: base + px * 1000 })) as never;
    const px = (time: number): number => (time - base) / 1000;
    const clusters = clusterMovements(raw, 0, px, 15);
    for (let i = 1; i < clusters.length; i++) expect(clusters[i]!.x - clusters[i - 1]!.x).toBeGreaterThanOrEqual(15);
    expect(clusters.map((c) => c.movements.length)).toEqual([3, 3]);
    expect(clusters[0]).toMatchObject({ inCents: 300, balanceCents: 300, openingCents: 0 });
    expect(clusters[1]).toMatchObject({ inCents: 300, balanceCents: 600, openingCents: 300 });
  });
});
