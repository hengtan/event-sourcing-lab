import { t } from "../../lib/i18n";
import { localeFor } from "../../lib/money";
import type { Line } from "./model";

export type Filter = "all" | "in" | "out";

export interface Entry {
  line: Line;
  index: number;
  balance: number;
}

export interface Day {
  key: string;
  label: string;
  entries: Entry[];
  balance: number;
}

export function withBalance(lines: readonly Line[]): Entry[] {
  let balance = 0;
  return lines.map((line, index) => {
    balance += line.amount;
    return { line, index, balance };
  });
}

export function totals(lines: readonly Line[]): { inflow: number; outflow: number } {
  return lines.reduce(
    (sum, l) => ({ inflow: sum.inflow + Math.max(l.amount, 0), outflow: sum.outflow + Math.min(l.amount, 0) }),
    { inflow: 0, outflow: 0 },
  );
}

export const passes = (filter: Filter, line: Line): boolean =>
  filter === "all" || (filter === "in" ? line.amount > 0 : line.amount < 0);

const dayKey = (at: string): string => {
  const d = new Date(at);
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, "0")}-${String(d.getDate()).padStart(2, "0")}`;
};

export function dayLabel(at: string, now: Date = new Date()): string {
  const day = new Date(at);
  const start = (d: Date) => new Date(d.getFullYear(), d.getMonth(), d.getDate()).getTime();
  const diff = Math.round((start(now) - start(day)) / 86_400_000);
  if (diff === 0) return t("statement.today");
  if (diff === 1) return t("statement.yesterday");
  const text = day.toLocaleDateString(localeFor(), { weekday: "long", day: "numeric", month: "long" });
  return text.charAt(0).toUpperCase() + text.slice(1);
}

export function groupByDay(entries: readonly Entry[], all: readonly Entry[], now: Date = new Date()): Day[] {
  const lastBalanceOf = new Map<string, number>();
  for (const e of all) lastBalanceOf.set(dayKey(e.line.at), e.balance);
  const days: Day[] = [];
  for (const entry of [...entries].reverse()) {
    const key = dayKey(entry.line.at);
    const current = days[days.length - 1];
    if (current?.key === key) current.entries.push(entry);
    else days.push({ key, label: dayLabel(entry.line.at, now), entries: [entry], balance: lastBalanceOf.get(key) ?? entry.balance });
  }
  return days;
}
