import { toCents } from "./money";
import type { SeriesLine } from "./series";

export interface Movement {
  index: number;
  kind: string;
  cents: number;
  at: string;
  time: number;
  balanceCents: number;
  reference: string | null;
}

export interface HistorySummary {
  startCents: number;
  endCents: number;
  netCents: number;
  inCents: number;
  outCents: number;
  largestInCents: number;
  largestOutCents: number;
  largestInAt?: number;
  largestOutAt?: number;
  count: number;
  averageCents: number;
}

export interface History {
  start: number;
  end: number;
  openingCents: number;
  movements: Movement[];
  historyStart?: number;
  summary: HistorySummary;
}

const HOUR = 3_600_000;

const startOfDay = (date: Date, offset = 0): number => new Date(date.getFullYear(), date.getMonth(), date.getDate() + offset).getTime();

export function buildHistory(lines: readonly SeriesLine[], days: number, now: Date = new Date()): History {
  const span = Math.max(1, Math.floor(days));
  const end = now.getTime();
  const rangeStart = startOfDay(now, -span);
  const ordered = lines
    .map((line, index) => ({ line, index, time: Date.parse(line.at) }))
    .filter((e) => Number.isFinite(e.time))
    .sort((a, b) => a.time - b.time || a.index - b.index);

  const firstTime = ordered[0]?.time;
  const clipped = firstTime !== undefined && firstTime > rangeStart;
  const start = clipped ? Math.max(rangeStart, firstTime - Math.max(2 * HOUR, (end - firstTime) * 0.04)) : rangeStart;

  let running = 0;
  let opening = 0;
  const movements: Movement[] = [];
  for (const e of ordered) {
    const cents = toCents(e.line.amount);
    running += cents;
    if (e.time < start) {
      opening = running;
      continue;
    }
    if (cents === 0 || e.time > end) continue;
    movements.push({ index: e.index, kind: e.line.kind, cents, at: e.line.at, time: e.time, balanceCents: running, reference: e.line.reference ?? null });
  }

  let inCents = 0;
  let outCents = 0;
  let largestIn = 0;
  let largestOut = 0;
  let largestInAt: number | undefined;
  let largestOutAt: number | undefined;
  for (const m of movements) {
    if (m.cents > 0) {
      inCents += m.cents;
      if (m.cents > largestIn) {
        largestIn = m.cents;
        largestInAt = m.time;
      }
    } else {
      outCents += -m.cents;
      if (-m.cents > largestOut) {
        largestOut = -m.cents;
        largestOutAt = m.time;
      }
    }
  }

  const count = movements.length;
  const endCents = movements[count - 1]?.balanceCents ?? opening;
  return {
    start,
    end,
    openingCents: opening,
    movements,
    historyStart: clipped ? firstTime : undefined,
    summary: {
      startCents: opening,
      endCents,
      netCents: endCents - opening,
      inCents,
      outCents,
      largestInCents: largestIn,
      largestOutCents: largestOut,
      largestInAt,
      largestOutAt,
      count,
      averageCents: count === 0 ? 0 : Math.round((inCents + outCents) / count),
    },
  };
}

export interface Cluster {
  movements: Movement[];
  x: number;
  time: number;
  balanceCents: number;
  openingCents: number;
  inCents: number;
  outCents: number;
}

export function clusterMovements(movements: readonly Movement[], openingCents: number, xOf: (time: number) => number, gap: number): Cluster[] {
  const clusters: Cluster[] = [];
  let anchor = -Infinity;
  let before = openingCents;
  for (const m of movements) {
    const x = xOf(m.time);
    let current = clusters[clusters.length - 1];
    if (!current || x - anchor > gap) {
      current = { movements: [], x, time: m.time, balanceCents: m.balanceCents, openingCents: before, inCents: 0, outCents: 0 };
      clusters.push(current);
      anchor = x;
    }
    current.movements.push(m);
    current.time = m.time;
    current.x = x;
    current.balanceCents = m.balanceCents;
    if (m.cents > 0) current.inCents += m.cents;
    else current.outCents += -m.cents;
    before = m.balanceCents;
  }
  const merged: Cluster[] = [];
  for (const c of clusters) {
    const prev = merged[merged.length - 1];
    if (prev && c.x - prev.x < gap) {
      prev.movements.push(...c.movements);
      prev.x = c.x;
      prev.time = c.time;
      prev.balanceCents = c.balanceCents;
      prev.inCents += c.inCents;
      prev.outCents += c.outCents;
    } else {
      merged.push(c);
    }
  }
  return merged;
}
