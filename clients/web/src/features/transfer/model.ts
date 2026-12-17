import { t, type Key } from "../../lib/i18n";
import { localeFor } from "../../lib/money";

export interface TransferView {
  transferId: string;
  status: string;
  failureReason?: string | null;
  history: string[];
  fromAccountId?: string | null;
  toAccountId?: string | null;
  amount?: number | null;
  startedAt?: string | null;
  updatedAt?: string | null;
  steps?: { entry: string; at?: string | null }[] | null;
  correlationId?: string | null;
  receiptCode?: string | null;
}

const finalStatuses = ["Completed", "Compensated", "NeedsAttention"];

export const isFinal = (transfer: TransferView): boolean => finalStatuses.includes(transfer.status);

export const stepOrder = [
  { name: "debit-source", label: () => t("transfer.step.debit-source") },
  { name: "credit-destination", label: () => t("transfer.step.credit-destination") },
  { name: "notify-participants", label: () => t("transfer.step.notify-participants") },
] as const;

export type StepState = "waiting" | "done" | "failed" | "compensated";

export interface StepView {
  name: string;
  label: string;
  state: StepState;
  wasDone: boolean;
  at?: string;
}

export function stepsFrom(history: readonly string[], steps: TransferView["steps"] = null): StepView[] {
  return stepOrder.map(({ name, label }) => {
    const events = history.filter((h) => h.startsWith(`${name}:`)).map((h) => h.slice(name.length + 1));
    const last = events[events.length - 1];
    const state: StepState = last === "done" || last === "failed" || last === "compensated" ? last : "waiting";
    const stamped = (steps ?? []).filter((s) => s.entry.startsWith(`${name}:`) && s.at);
    return { name, label: label(), state, wasDone: events.includes("done"), at: stamped[stamped.length - 1]?.at ?? undefined };
  });
}

export const stateLabel = (state: StepState): string => t(`transfer.state.${state}`);

/**
 * What a step reads like while the transfer runs or once it has stopped. A step that never ran on a finished transfer
 * says it was not executed, and a step undone after it was done says so.
 */
export function stepStatusText(step: StepView, running: boolean): string {
  const base = step.state === "waiting" && !running ? t("transfer.notExecuted") : stateLabel(step.state);
  return `${base}${step.state === "compensated" && step.wasDone ? t("transfer.afterDone") : ""}`;
}

export const clock = (at: string, currency?: string): string =>
  new Date(at).toLocaleTimeString(localeFor(currency), { hour: "2-digit", minute: "2-digit", second: "2-digit" });

export const dateTimeOf = (at: string, currency?: string): string =>
  new Date(at).toLocaleString(localeFor(currency), { day: "numeric", month: "short", year: "numeric", hour: "2-digit", minute: "2-digit" }).replace(/\./g, "");

export interface LogRow {
  entry: string;
  label: string;
  at?: string;
}

const logOutcomes = ["done", "failed", "compensated", "compensation_exhausted"] as const;

const logEnds = ["completed", "compensated"] as const;

function entryLabel(entry: string): string {
  const end = logEnds.find((e) => e === entry);
  if (end) return t(`transfer.log.end.${end}`);
  const cut = entry.lastIndexOf(":");
  const step = cut < 0 ? undefined : stepOrder.find((s) => s.name === entry.slice(0, cut));
  const outcome = logOutcomes.find((o) => o === entry.slice(cut + 1));
  return step && outcome ? t("transfer.log.step", { step: step.label(), outcome: t(`transfer.log.${outcome}`) }) : t("transfer.log.unknown");
}

/**
 * One row for each entry of the saga's own log, in the order it was written. The time comes from the stamp at the
 * same position, and only when that stamp is for the same entry, so a row never borrows the time of another one.
 */
export function logRows(history: readonly string[], steps: TransferView["steps"] = null): LogRow[] {
  return history.map((entry, index) => {
    const stamp = steps?.[index];
    return { entry, label: entryLabel(entry), at: stamp && stamp.entry === entry && stamp.at ? stamp.at : undefined };
  });
}

const known = ["Completed", "Compensated", "NeedsAttention", "Compensating"];

export const headline = (status: string): string => t(`transfer.head.${known.includes(status) ? status : "default"}` as Key);

export const outcome = (status: string): string => t(`transfer.out.${known.includes(status) ? status : "default"}` as Key);

export function failureText(reason: string | null | undefined): string | undefined {
  if (!reason) return undefined;
  if (/not found/i.test(reason)) return t("transfer.fail.notFound");
  if (/insufficient|funds/i.test(reason)) return t("transfer.fail.funds");
  return t("transfer.fail.default");
}
