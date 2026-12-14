import type { Claims } from "../../lib/claims";

export const MOVEMENT_TYPES = ["deposit", "withdrawal", "card", "transfer-in", "transfer-out", "transfer-reversal"] as const;
export type MovementType = (typeof MOVEMENT_TYPES)[number];
export type Metric = "total" | "count";

export interface Movement {
  type: string;
  count: number;
  totalMinor: number;
  priorCount: number | null;
  priorTotalMinor: number | null;
  countDelta: number | null;
  totalDeltaMinor: number | null;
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
  exponent: number;
  from: string;
  to: string;
  lastMovementAt: string | null;
  types: string[];
  weeks: Week[];
  totals: Movement[];
}

export interface Bar {
  week: string;
  start: string;
  now: number;
  prior: number | null;
}

export const isTenantAdmin = (claims: Claims): boolean => claims.roles.includes("admin") && !!claims.tenant;

export const toMajor = (minor: number, exponent: number): number => minor / 10 ** exponent;

export const movementOf = (movements: readonly Movement[], type: string): Movement | undefined => movements.find((m) => m.type === type);

export function barsOf(series: Series, type: string, metric: Metric): Bar[] {
  return series.weeks.map((w) => {
    const m = movementOf(w.movements, type);
    const now = metric === "total" ? (m?.totalMinor ?? 0) : (m?.count ?? 0);
    const prior = metric === "total" ? (m?.priorTotalMinor ?? null) : (m?.priorCount ?? null);
    return { week: w.week, start: w.start, now, prior };
  });
}

export function niceMax(value: number): number {
  if (value <= 0) return 1;
  const magnitude = 10 ** Math.floor(Math.log10(value));
  const step = [1, 2, 2.5, 5, 10].find((s) => s * magnitude >= value) ?? 10;
  return step * magnitude;
}
