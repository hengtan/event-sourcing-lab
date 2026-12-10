export type OpsStatus = "Open" | "InProgress" | "Resolved";

export interface OpsItem {
  id: string;
  kind: string;
  subject: string;
  detail: string;
  openedAt: string;
  dueAt: string;
  owner?: string | null;
  status: string;
  resolution?: string | null;
  resolvedAt?: string | null;
  overdue: boolean;
  history: { at: string; actor: string; action: string; note?: string | null }[];
}

export const filters: readonly (OpsStatus | "All")[] = ["All", "Open", "InProgress", "Resolved"];

/** Whole hours when there are at least two, minutes otherwise. Never zero: a deadline a second away still reads as one minute. */
export function span(ms: number): { unit: "hours" | "minutes"; n: number } {
  const minutes = Math.max(1, Math.round(Math.abs(ms) / 60_000));
  return minutes >= 120 ? { unit: "hours", n: Math.round(minutes / 60) } : { unit: "minutes", n: minutes };
}

export type Deadline = { tone: "ok" | "late" | "closed" | "closedLate"; ms: number };

export function deadline(item: Pick<OpsItem, "status" | "dueAt" | "resolvedAt">, now: number): Deadline {
  const due = Date.parse(item.dueAt);
  if (item.status === "Resolved") {
    return { tone: Date.parse(item.resolvedAt ?? item.dueAt) <= due ? "closed" : "closedLate", ms: 0 };
  }
  return { tone: now > due ? "late" : "ok", ms: due - now };
}
