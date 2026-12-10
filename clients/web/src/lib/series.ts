import { toCents } from "./money";

export interface SeriesLine {
  kind: string;
  amount: number;
  at: string;
  reference?: string | null;
}

export interface LastMove {
  index: number;
  kind: string;
  cents: number;
  at: string;
  reference: string | null;
}

export interface DayBucket {
  day: number;
  endsAt: number;
  closeCents: number;
  inCents: number;
  outCents: number;
  count: number;
  last?: LastMove;
}

export const RANGES = [7, 30, 90] as const;
export type Range = (typeof RANGES)[number];

const startOfDay = (date: Date, offset = 0): number => new Date(date.getFullYear(), date.getMonth(), date.getDate() + offset).getTime();

export function buildSeries(lines: readonly SeriesLine[], days: number, now: Date = new Date()): DayBucket[] {
  const span = Math.max(1, Math.floor(days));
  const buckets: DayBucket[] = [];
  for (let i = span; i >= 0; i--) {
    const day = startOfDay(now, -i);
    buckets.push({ day, endsAt: startOfDay(now, -i + 1) - 1, closeCents: 0, inCents: 0, outCents: 0, count: 0 });
  }
  const first = buckets[0]!.day;
  const ordered = lines
    .map((line, index) => ({ line, index, time: Date.parse(line.at) }))
    .filter((e) => Number.isFinite(e.time))
    .sort((a, b) => a.time - b.time || a.index - b.index);

  let running = 0;
  let cursor = 0;
  for (const e of ordered) {
    const cents = toCents(e.line.amount);
    if (e.time < first) {
      running += cents;
      continue;
    }
    while (cursor < buckets.length - 1 && e.time > buckets[cursor]!.endsAt) {
      buckets[cursor]!.closeCents = running;
      cursor++;
    }
    running += cents;
    const bucket = buckets[cursor]!;
    bucket.count++;
    if (cents > 0) bucket.inCents += cents;
    if (cents < 0) bucket.outCents += -cents;
    bucket.last = { index: e.index, kind: e.line.kind, cents, at: e.line.at, reference: e.line.reference ?? null };
  }
  for (let i = cursor; i < buckets.length; i++) buckets[i]!.closeCents = running;
  return buckets;
}

export function rangeTotals(buckets: readonly DayBucket[]): { inCents: number; outCents: number; changeCents: number } {
  let inCents = 0;
  let outCents = 0;
  for (const b of buckets) {
    inCents += b.inCents;
    outCents += b.outCents;
  }
  return { inCents, outCents, changeCents: inCents - outCents };
}

export function positionAtEndOfDay(lines: readonly SeriesLine[], endsAt: number): number {
  let position = 0;
  lines.forEach((line, index) => {
    if (Date.parse(line.at) <= endsAt) position = index;
  });
  return position;
}

export function dayIndexOfPosition(buckets: readonly DayBucket[], lines: readonly SeriesLine[], position: number): number {
  const line = lines[position];
  if (!line) return buckets.length - 1;
  const time = Date.parse(line.at);
  const found = buckets.findIndex((b) => time <= b.endsAt);
  return found === -1 ? buckets.length - 1 : found;
}
