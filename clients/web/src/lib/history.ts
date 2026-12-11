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

export interface DayFlow {
  day: number;
  from: number;
  to: number;
  inCents: number;
  outCents: number;
  count: number;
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
  flows: DayFlow[];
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

  const flows: DayFlow[] = [];
  for (let day = startOfDay(new Date(start)); day <= end; day = startOfDay(new Date(day), 1)) {
    flows.push({ day, from: Math.max(day, start), to: Math.min(startOfDay(new Date(day), 1), end), inCents: 0, outCents: 0, count: 0 });
  }
  let inCents = 0;
  let outCents = 0;
  let largestIn = 0;
  let largestOut = 0;
  let largestInAt: number | undefined;
  let largestOutAt: number | undefined;
  for (const m of movements) {
    const flow = flows.find((f) => m.time >= f.day && m.time < startOfDay(new Date(f.day), 1)) ?? flows[flows.length - 1];
    if (flow) flow.count++;
    if (m.cents > 0) {
      inCents += m.cents;
      if (m.cents > largestIn) {
        largestIn = m.cents;
        largestInAt = m.time;
      }
      if (flow) flow.inCents += m.cents;
    } else {
      outCents += -m.cents;
      if (-m.cents > largestOut) {
        largestOut = -m.cents;
        largestOutAt = m.time;
      }
      if (flow) flow.outCents += -m.cents;
    }
  }

  const count = movements.length;
  const endCents = movements[count - 1]?.balanceCents ?? opening;
  return {
    start,
    end,
    openingCents: opening,
    movements,
    flows,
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

export function movementAtPosition(history: History, position: number): number {
  let found = -1;
  history.movements.forEach((m, i) => {
    if (m.index <= position) found = i;
  });
  return found;
}
