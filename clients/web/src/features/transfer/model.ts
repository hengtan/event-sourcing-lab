import { t, type Key } from "../../lib/i18n";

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

const known = ["Completed", "Compensated", "NeedsAttention", "Compensating"];

export const headline = (status: string): string => t(`transfer.head.${known.includes(status) ? status : "default"}` as Key);

export const outcome = (status: string): string => t(`transfer.out.${known.includes(status) ? status : "default"}` as Key);

export function failureText(reason: string | null | undefined): string | undefined {
  if (!reason) return undefined;
  if (/not found/i.test(reason)) return t("transfer.fail.notFound");
  if (/insufficient|funds/i.test(reason)) return t("transfer.fail.funds");
  return t("transfer.fail.default");
}
