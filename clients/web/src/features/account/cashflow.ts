import { t } from "../../lib/i18n";
import { toCents } from "../../lib/money";

export type Period = "week" | "month";

export interface FlowLine {
  kind: string;
  amount: number;
  at: string;
  reference?: string | null;
  counterpartyAccountId?: string | null;
  revision?: number | null;
}

export interface Bucket {
  period: Period;
  key: string;
  startMs: number;
  endMs: number;
  asOfMs: number;
  inCents: number;
  outCents: number;
  netCents: number;
  inCount: number;
  outCount: number;
  partial: boolean;
  ongoing: boolean;
}

export type NetState = "surplus" | "even" | "shortfall";

export const netState = (cents: number): NetState => (cents > 0 ? "surplus" : cents < 0 ? "shortfall" : "even");

export interface Reconciliation {
  inCents: number;
  outCents: number;
  internalCents: number;
  reversedCents: number;
  openingCents: number;
  balanceCents: number;
  internalCount: number;
  reversedCount: number;
  openingCount: number;
  openingReference: string | undefined;
  openingMs: number | undefined;
  firstMs: number | undefined;
  openedMs: number | undefined;
  lastMs: number | undefined;
}

export interface Cashflow {
  weeks: Bucket[];
  months: Bucket[];
  reconciliation: Reconciliation;
  empty: boolean;
  quiet: Record<Period, boolean>;
  undated: number;
  firstMs: number | undefined;
}

export const MAX_WEEKS = 13;
export const MAX_MONTHS = 12;

const REFUND_SUFFIX = ":refund";
const DEBIT_SUFFIX = ":debit";
const CREDIT_SUFFIX = ":credit";
const OPENED_KIND = "account-opened";
const DAY_MS = 86_400_000;
const EARLIEST_MS = Date.UTC(2000, 0, 1);

export type Class = "in" | "out" | "internal" | "reversed" | "opening" | "none";

export const dayStart = (ms: number): number => {
  const d = new Date(ms);
  return new Date(d.getFullYear(), d.getMonth(), d.getDate()).getTime();
};

export function dateOf(at: string, nowMs: number): number | undefined {
  const ms = Date.parse(at);
  return Number.isFinite(ms) && ms >= EARLIEST_MS && ms <= nowMs + DAY_MS ? ms : undefined;
}

const addDays = (ms: number, days: number): number => {
  const d = new Date(ms);
  return new Date(d.getFullYear(), d.getMonth(), d.getDate() + days).getTime();
};

export const weekStart = (ms: number): number => {
  const d = new Date(ms);
  return new Date(d.getFullYear(), d.getMonth(), d.getDate() - ((d.getDay() + 6) % 7)).getTime();
};

export const monthStart = (ms: number): number => {
  const d = new Date(ms);
  return new Date(d.getFullYear(), d.getMonth(), 1).getTime();
};

const nextMonth = (start: number): number => {
  const d = new Date(start);
  return new Date(d.getFullYear(), d.getMonth() + 1, 1).getTime();
};

const previousMonth = (start: number): number => {
  const d = new Date(start);
  return new Date(d.getFullYear(), d.getMonth() - 1, 1).getTime();
};

const monthEnd = (start: number): number => {
  const d = new Date(start);
  return new Date(d.getFullYear(), d.getMonth() + 1, 0).getTime();
};

const isoDay = (ms: number): string => {
  const d = new Date(ms);
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, "0")}-${String(d.getDate()).padStart(2, "0")}`;
};

const stemOf = (reference: string | null | undefined, suffix: string): string | undefined =>
  reference && reference.endsWith(suffix) ? reference.slice(0, reference.length - suffix.length) : undefined;

function orderOf(lines: readonly FlowLine[]): number[] {
  const order = lines.map((_, i) => i);
  if (!lines.every((l) => typeof l.revision === "number" && Number.isFinite(l.revision))) return order;
  return order.sort((a, b) => lines[a]!.revision! - lines[b]!.revision! || a - b);
}

export function openingIndex(lines: readonly FlowLine[]): number {
  const order = orderOf(lines);
  const opened = order.findIndex((i) => lines[i]!.kind === OPENED_KIND);
  if (opened < 0) return -1;
  for (let k = opened + 1; k < order.length; k++) {
    const i = order[k]!;
    const line = lines[i]!;
    if (toCents(line.amount) === 0) continue;
    const plain = line.kind === "deposit" && toCents(line.amount) > 0 && !line.counterpartyAccountId && !line.reference?.endsWith(CREDIT_SUFFIX) && !line.reference?.endsWith(REFUND_SUFFIX);
    return plain ? i : -1;
  }
  return -1;
}

function classify(lines: readonly FlowLine[], own: ReadonlySet<string>): Class[] {
  const refunded = new Set<string>();
  for (const line of lines) {
    const stem = stemOf(line.reference, REFUND_SUFFIX);
    if (stem !== undefined && toCents(line.amount) > 0) refunded.add(stem);
  }
  const opening = openingIndex(lines);
  return lines.map((line, i) => {
    const cents = toCents(line.amount);
    if (cents === 0) return "none";
    if (i === opening) return "opening";
    if (cents > 0 && stemOf(line.reference, REFUND_SUFFIX) !== undefined) return "reversed";
    const debitStem = cents < 0 ? stemOf(line.reference, DEBIT_SUFFIX) : undefined;
    if (debitStem !== undefined && refunded.has(debitStem)) return "reversed";
    if (line.counterpartyAccountId && own.has(line.counterpartyAccountId.toLowerCase())) return "internal";
    return cents > 0 ? "in" : "out";
  });
}

export function reconcile(lines: readonly FlowLine[], own: ReadonlySet<string>, nowMs: number = Date.now(), classes: readonly Class[] = classify(lines, own)): Reconciliation {
  const r: Reconciliation = { inCents: 0, outCents: 0, internalCents: 0, reversedCents: 0, openingCents: 0, balanceCents: 0, internalCount: 0, reversedCount: 0, openingCount: 0, openingReference: undefined, openingMs: undefined, firstMs: undefined, openedMs: undefined, lastMs: undefined };
  let moneyFirst: number | undefined;
  let anyFirst: number | undefined;
  lines.forEach((line, i) => {
    const cents = toCents(line.amount);
    r.balanceCents += cents;
    const ms = dateOf(line.at, nowMs);
    if (ms !== undefined) {
      if (cents !== 0) moneyFirst = moneyFirst === undefined || ms < moneyFirst ? ms : moneyFirst;
      anyFirst = anyFirst === undefined || ms < anyFirst ? ms : anyFirst;
      r.lastMs = r.lastMs === undefined || ms > r.lastMs ? ms : r.lastMs;
    }
    switch (classes[i]) {
      case "in":
        r.inCents += cents;
        break;
      case "out":
        r.outCents += -cents;
        break;
      case "internal":
        r.internalCents += cents;
        r.internalCount++;
        break;
      case "reversed":
        r.reversedCents += cents;
        r.reversedCount++;
        break;
      case "opening":
        r.openingCents += cents;
        r.openingCount++;
        r.openingReference = r.openingReference ?? (line.reference?.trim() || undefined);
        r.openingMs = r.openingMs ?? ms;
        break;
      default:
        break;
    }
  });
  r.firstMs = moneyFirst ?? anyFirst;
  r.openedMs = anyFirst;
  return r;
}

function empty(period: Period, startMs: number, endMs: number, firstDay: number, today: number): Bucket {
  const ongoing = endMs >= today;
  return { period, key: isoDay(startMs), startMs, endMs, asOfMs: Math.min(endMs, today), inCents: 0, outCents: 0, netCents: 0, inCount: 0, outCount: 0, partial: startMs < firstDay || ongoing, ongoing };
}

function bucketsFor(period: Period, first: number, last: number, today: number, opened: number): Bucket[] {
  const out: Bucket[] = [];
  const firstDay = dayStart(Math.min(first, opened));
  if (period === "week") {
    const end = weekStart(last);
    const begin = weekStart(first);
    let s = end;
    for (let n = 0; n < MAX_WEEKS && s >= begin; n++) {
      out.unshift(empty(period, s, addDays(s, 6), firstDay, today));
      s = addDays(s, -7);
    }
    return out;
  }
  const end = monthStart(last);
  const begin = monthStart(first);
  let s = end;
  for (let n = 0; n < MAX_MONTHS && s >= begin; n++) {
    out.unshift(empty(period, s, monthEnd(s), firstDay, today));
    s = previousMonth(s);
  }
  return out;
}

export function aggregateCashflow(lines: readonly FlowLine[], own: ReadonlySet<string>, now: Date = new Date()): Cashflow {
  const nowMs = now.getTime();
  const classes = classify(lines, own);
  const reconciliation = reconcile(lines, own, nowMs, classes);
  const undated = lines.filter((l) => dateOf(l.at, nowMs) === undefined).length;
  const quiet = { week: false, month: false };
  if (reconciliation.firstMs === undefined || reconciliation.lastMs === undefined) return { weeks: [], months: [], reconciliation, empty: true, quiet, undated, firstMs: undefined };
  const first = reconciliation.firstMs;
  const last = Math.max(reconciliation.lastMs, nowMs);
  const today = dayStart(last);
  const weeks = bucketsFor("week", first, last, today, reconciliation.openedMs ?? first);
  const months = bucketsFor("month", first, last, today, reconciliation.openedMs ?? first);
  const weekIndex = new Map(weeks.map((b, i) => [b.startMs, i]));
  const monthIndex = new Map(months.map((b, i) => [b.startMs, i]));
  lines.forEach((line, i) => {
    const ms = dateOf(line.at, nowMs);
    const cls = classes[i];
    if (ms === undefined || (cls !== "in" && cls !== "out")) return;
    const cents = toCents(line.amount);
    for (const [list, index, start] of [[weeks, weekIndex, weekStart(ms)], [months, monthIndex, monthStart(ms)]] as const) {
      const bucket = list[index.get(start) ?? -1];
      if (!bucket) continue;
      if (cls === "in") {
        bucket.inCents += cents;
        bucket.inCount++;
      } else {
        bucket.outCents += -cents;
        bucket.outCount++;
      }
    }
  });
  for (const bucket of [...weeks, ...months]) bucket.netCents = bucket.inCents - bucket.outCents;
  const moved = reconciliation.inCents !== 0 || reconciliation.outCents !== 0;
  const shownWeeks = weeks;
  const shownMonths = months;
  const idle = (list: readonly Bucket[]): boolean => list.every((b) => b.inCount === 0 && b.outCount === 0);
  return { weeks: shownWeeks, months: shownMonths, reconciliation, empty: !moved, quiet: { week: moved && idle(shownWeeks), month: moved && idle(shownMonths) }, undated, firstMs: first };
}

export function daysBetween(fromMs: number, toMs: number): number {
  const a = new Date(fromMs);
  const b = new Date(toMs);
  return Math.round((Date.UTC(b.getFullYear(), b.getMonth(), b.getDate()) - Date.UTC(a.getFullYear(), a.getMonth(), a.getDate())) / 86_400_000);
}

export interface Totals {
  inCents: number;
  outCents: number;
  netCents: number;
}

export function totalsOf(buckets: readonly Bucket[]): Totals {
  const inCents = buckets.reduce((sum, b) => sum + b.inCents, 0);
  const outCents = buckets.reduce((sum, b) => sum + b.outCents, 0);
  return { inCents, outCents, netCents: inCents - outCents };
}

export function defaultIndex(buckets: readonly Bucket[]): number {
  for (let i = buckets.length - 1; i >= 0; i--) {
    const b = buckets[i]!;
    if (!b.partial && (b.inCents !== 0 || b.outCents !== 0)) return i;
  }
  for (let i = buckets.length - 1; i >= 0; i--) if (buckets[i]!.inCents !== 0 || buckets[i]!.outCents !== 0) return i;
  return Math.max(0, buckets.length - 1);
}

function dayParts(ms: number, locale: string): { day: string; month: string } {
  const parts = new Intl.DateTimeFormat(locale, { day: "numeric", month: "short" }).formatToParts(new Date(ms));
  return {
    day: parts.find((p) => p.type === "day")?.value ?? "",
    month: (parts.find((p) => p.type === "month")?.value ?? "").replace(/\.$/, ""),
  };
}

const monthFirst = (locale: string): boolean => locale.startsWith("en-US");

export function dayText(ms: number, locale: string): string {
  const { day, month } = dayParts(ms, locale);
  return monthFirst(locale) ? `${month} ${day}` : `${day} ${month}`;
}

export function dayOnly(ms: number, locale: string): string {
  return dayParts(ms, locale).day;
}

export function monthOnly(ms: number, locale: string): string {
  return dayParts(ms, locale).month;
}

const yearOf = (ms: number): number => new Date(ms).getFullYear();

const withYear = (ms: number, locale: string): string => {
  const { day, month } = dayParts(ms, locale);
  return monthFirst(locale) ? `${month} ${day}, ${yearOf(ms)}` : `${day} ${month} ${yearOf(ms)}`;
};

export function periodTitle(bucket: Bucket, locale: string): string {
  if (bucket.period === "month") {
    const text = new Intl.DateTimeFormat(locale, { month: "long", year: "numeric" }).format(new Date(bucket.startMs));
    return text.charAt(0).toUpperCase() + text.slice(1);
  }
  const through = bucket.ongoing && bucket.asOfMs < bucket.endMs;
  const endMs = through ? bucket.asOfMs : bucket.endMs;
  const key = through ? "cash.rangeThrough" : "cash.range";
  if (yearOf(bucket.startMs) !== yearOf(endMs)) return t(key, { from: withYear(bucket.startMs, locale), to: withYear(endMs, locale) });
  const a = dayParts(bucket.startMs, locale);
  const b = dayParts(endMs, locale);
  if (a.month !== b.month) return t(key, { from: dayText(bucket.startMs, locale), to: dayText(endMs, locale) });
  return monthFirst(locale) ? t(key, { from: `${a.month} ${a.day}`, to: b.day }) : t(key, { from: a.day, to: `${b.day} ${b.month}` });
}
