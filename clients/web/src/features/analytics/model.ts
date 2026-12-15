import type { Claims } from "../../lib/claims";

export const MOVEMENT_TYPES = ["deposit", "withdrawal", "card", "transfer-in", "transfer-out", "transfer-reversal"] as const;
export type MovementType = (typeof MOVEMENT_TYPES)[number];
export type Metric = "total" | "count";

export interface Movement {
  type: string;
  count: number;
  totalMinor: string;
  priorCount: number | null;
  priorTotalMinor: string | null;
  countDelta: number | null;
  totalDeltaMinor: string | null;
  totalChangeBasisPoints: number | null;
}

export interface Week {
  week: string;
  start: string;
  priorWeek: string | null;
  movements: Movement[];
}

export interface Series {
  tenantId: string;
  currency: string;
  timeZone: string;
  exponent: number;
  from: string;
  to: string;
  lastMovementAt: string | null;
  types: string[];
  weeks: Week[];
  totals: Movement[];
}

/** `now` and `prior` place the bar on the chart and may round past 2^53; `nowExact` and `priorExact` are the integers the table prints. */
export interface Bar {
  week: string;
  start: string;
  now: number;
  prior: number | null;
  nowExact: string;
  priorExact: string | null;
}

export const isTenantAdmin = (claims: Claims): boolean => claims.roles.includes("admin") && !!claims.tenant;

export const toMajor = (minor: number, exponent: number): number => minor / 10 ** exponent;

/** Places the decimal point in an integer string of minor units without going through a JavaScript number, so nothing rounds. */
export function minorToDecimal(minor: string, exponent: number): string {
  const match = /^(-?)(\d+)$/.exec(minor.trim());
  if (!match) throw new Error(`Not an integer amount in minor units: ${minor}`);
  const sign = match[1] ?? "";
  const digits = match[2] ?? "";
  if (exponent <= 0) return `${sign}${digits}`;
  const padded = digits.padStart(exponent + 1, "0");
  return `${sign}${padded.slice(0, -exponent)}.${padded.slice(-exponent)}`;
}

/** The change from prior to now as a ratio, worked out in BigInt so that "no change" and "from zero" are decided on the exact values. */
export function changeRatio(now: string, prior: string): number | null {
  const base = BigInt(prior);
  if (base === 0n) return null;
  return Number(((BigInt(now) - base) * 1_000_000n) / base) / 1_000_000;
}

export const movementOf = (movements: readonly Movement[], type: string): Movement | undefined => movements.find((m) => m.type === type);

export function barsOf(series: Series, type: string, metric: Metric): Bar[] {
  return series.weeks.map((w) => {
    const m = movementOf(w.movements, type);
    const nowExact = metric === "total" ? (m?.totalMinor ?? "0") : String(m?.count ?? 0);
    const prior = metric === "total" ? (m?.priorTotalMinor ?? null) : (m?.priorCount ?? null);
    const priorExact = prior === null ? null : String(prior);
    return { week: w.week, start: w.start, now: Number(nowExact), prior: priorExact === null ? null : Number(priorExact), nowExact, priorExact };
  });
}

export function niceMax(value: number): number {
  if (value <= 0) return 1;
  const magnitude = 10 ** Math.floor(Math.log10(value));
  const step = [1, 2, 2.5, 5, 10].find((s) => s * magnitude >= value) ?? 10;
  return step * magnitude;
}
